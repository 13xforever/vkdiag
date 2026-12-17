using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace VkDiag;

internal static partial class Program
{
    // ReSharper disable StringLiteralTypo
    private static readonly HashSet<string> ServiceBlockList =
    [
        "BasicDisplay",
        "WUDFRd",
        "HyperVideo",
        "MS Idd Device",
        "IndirectKmd",
        "spacedesk Graphics Adapter",
        "Miracast display port driver V3",

        "LuminonCore IDDCX Adapter",
        "Parsec Virtual Display Adapter",
    ];
    // ReSharper restore StringLiteralTypo

    private static (bool hasInactive, bool hasVulkan) CheckGpuDrivers()
    {
        var gpuGuidList = new HashSet<string>();
        var inactiveGpuGuidList = new HashSet<string>();
        var vulkanGpuGuidList = new HashSet<string>();
        var driverVkEntries = new[]
        {
            "VulkanDriverName", "VulkanDriverNameWoW",
            "VulkanImplicitLayers", "VulkanImplicitLayersWow",
            "VulkanExplicitLayers", "VulkanExplicitLayersWow",
        };
        var baseVideoPath = @"SYSTEM\CurrentControlSet\Control\Video";
        using (var videoKey = Registry.LocalMachine.OpenSubKey(baseVideoPath))
        {
            if (videoKey == null)
            {
                WriteLogLine(ConsoleColor.Red, "Failed to enumerate GPU drivers");
                return (false, false);
            }

            foreach (var gpuGuid in videoKey.GetSubKeyNames())
            {
                using var gpuKey = videoKey.OpenSubKey(gpuGuid);
                if (gpuKey is null)
                    continue;
                        
                var gpuSubKeys = gpuKey.GetSubKeyNames();
                if (!gpuSubKeys.Contains("Video"))
                    continue;

                if (gpuSubKeys.Contains("0000"))
                    gpuGuidList.Add(gpuGuid);
                else
                {
                    using var videoSubKey = gpuKey.OpenSubKey("Video");
                    if ((videoSubKey?.GetValueNames().Contains("Service") ?? false)
                        && !ServiceBlockList.Contains(videoSubKey.GetValue("Service")))
                    {
                        inactiveGpuGuidList.Add(gpuGuid);
                    }
                }
            }
            WriteLogLine();
            WriteLogLine($"Found {gpuGuidList.Count} active GPU{(gpuGuidList.Count == 1 ? "" : "s")}:");
            foreach (var gpuGuid in inactiveGpuGuidList.Concat(gpuGuidList))
            {
                using var gpuKey = videoKey.OpenSubKey(gpuGuid);
                if (gpuKey == null)
                {
                    WriteLogLine(ConsoleColor.Red, "x", $"Failed to read driver info for GPU {gpuGuid}");
                    continue;
                }
                var name = "";
                if (inactiveGpuGuidList.Contains(gpuGuid))
                {
                    using (var gpuVideoKey = gpuKey.OpenSubKey("Video"))
                        name = ((string)gpuVideoKey?.GetValue("DeviceDesc"))?.Split(';').Last()
                               ?? (string)gpuVideoKey?.GetValue("Service")
                               ?? gpuGuid;
                    WriteLogLine(DefaultFgColor, "-", name);
                }
                else
                {
                    var vkReg = false;
                    var broken = false;
                    var brokenDriverRegistration = false;
                    var removedBroken = true;
                    var driverVer = "";
                    var driverDate = "";
                    var outputList = gpuKey.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"\d{4}")).ToList();
                    foreach (var output in outputList)
                    {
                        using var outputKey = gpuKey.OpenSubKey(output, autofix);
                        if (outputKey is null)
                            continue;

                        if (string.IsNullOrEmpty(driverVer))
                            driverVer = outputKey.GetValue("DriverVersion") as string;
                        if (string.IsNullOrEmpty(driverDate))
                            driverDate = outputKey.GetValue("DriverDate") as string;
                        if (string.IsNullOrEmpty(name))
                            name = outputKey.GetValue("DriverDesc") as string;
                        if (string.IsNullOrEmpty(name))
                        {
                            name = gpuGuid;
                            hasBrokenEntries = brokenDriverRegistration = true;
                        }

                        foreach (var entry in driverVkEntries)
                        {
                            var entryValue = outputKey.GetValue(entry);
                            if (entryValue is null)
                                continue;

                            var fixedList = new List<string>();
                            void ValidatePath(string p)
                            {
                                if (File.Exists(p))
                                {
                                    fixedList.Add(p);
                                    if (entry.StartsWith("VulkanDriverName"))
                                        hasProperVulkanDrivers = vkReg = true;
                                }
                                else
                                    hasBrokenEntries = broken = true;
                            }

                            if (entryValue is string[] multiline)
                                foreach (var p in multiline)
                                    ValidatePath(p);
                            else
                            {
                                var p = (string)entryValue;
                                ValidatePath(p);
                            }
                            if (!broken)
                                continue;

                            if (autofix)
                            {
                                RestartIfNotElevated();
                                try
                                {
                                    if (fixedList.Count is 0)
                                        outputKey.DeleteValue(entry);
                                    else if (fixedList.Count is 1)
                                        outputKey.SetValue(entry, fixedList[0]);
                                    else
                                        outputKey.SetValue(entry, fixedList.ToArray());
                                }
                                catch
                                {
                                    fixedEverything = removedBroken = false;
#if DEBUG
                                    WriteLogLine(ConsoleColor.Red, "x", $"Failed to fix {outputKey} @{entry}");
#endif
                                }
                            }
                            else
                                fixedEverything = removedBroken = false;
                        }
                    }

                    // device name with overall status
                    var color = ConsoleColor.White;
                    var status = "+";
                    if ((!broken || removedBroken) && !brokenDriverRegistration)
                    {
                        if (vkReg)
                        {
                            color = ConsoleColor.Green;
                            status = "v";
                            vulkanGpuGuidList.Add(gpuGuid);
                        }
                    }
                    else
                    {
                        color = ConsoleColor.DarkYellow;
                        status = "!";
                    }
                    WriteLogLine(color, status, name);
                    // per-gpu checks
                    if (brokenDriverRegistration)
                        WriteLogLine(ConsoleColor.Red, "x", "    Broken driver registration (?)");
                    if (!string.IsNullOrEmpty(driverVer))
                    {
                        if (!string.IsNullOrEmpty(driverDate))
                            driverVer += $" ({driverDate})";
                        WriteLogLine(DefaultFgColor, "+", "    Driver version: " + driverVer);

                        var hasDate = DateTime.TryParseExact(driverDate, "MM-dd-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var driverDateTime);
                        if (!hasDate)
                        {
                            var match = Regex.Match(driverDate, @"(?<month>\d{1,2})-(?<day>\d{1,2})-(?<year>\d{4})");
                            if (match.Success
                                && int.TryParse(match.Groups["year"].Value, out var year)
                                && int.TryParse(match.Groups["month"].Value, out var month)
                                && int.TryParse(match.Groups["day"].Value, out var day))
                            {
                                driverDateTime = new(year, month, day, 0, 0, 0, DateTimeKind.Utc);
                                hasDate = true;
                            }
                        }
                        if (hasDate)
                        {
                            if (driverDateTime < DateTime.UtcNow.AddMonths(-2))
                                WriteLogLine(ConsoleColor.DarkYellow, "!", "    Please consider updating your video driver");
                            else if (driverDateTime < DateTime.UtcNow.AddMonths(-6))
                            {
                                everythingIsFine = false;
                                WriteLogLine(ConsoleColor.Red, "x", "    Please update your video driver");
                            }
                        }
                    }
                    if (vkReg)
                        WriteLogLine(ConsoleColor.Green, "v", "    Proper Vulkan driver registration");
                    if (broken)
                    {
                        if (removedBroken)
                            WriteLogLine(ConsoleColor.Green, "+", "    Removed broken Vulkan registration entries");
                        else
                            WriteLogLine(ConsoleColor.DarkYellow, "!", "    Has broken Vulkan registration entries");
                    }
                }
            }
        }

        return (inactiveGpuGuidList.Count > 0, vulkanGpuGuidList.Count > 0);
    }
}