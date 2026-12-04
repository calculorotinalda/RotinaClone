using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Threading.Tasks;
using Microsoft.Win32;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Domain.Models;
using RotinaClone.Infrastructure.Native;

namespace RotinaClone.Infrastructure.Services
{
    public class WindowsDiskService : IDiskService
    {
        public async Task<List<DiskInfo>> GetDisksAsync()
        {
            var disks = await Task.Run(() =>
            {
                var list = new List<DiskInfo>();
                var diskMap = new Dictionary<int, DiskInfo>();

                // 1. Query Win32_DiskDrive first (always succeeds and returns all physical drives including USB)
                try
                {
                    using (var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_DiskDrive"))
                    using (var collection = searcher.Get())
                    {
                        foreach (ManagementObject drive in collection)
                        {
                            try
                            {
                                int index = Convert.ToInt32(drive["Index"]);
                                string model = drive["Model"]?.ToString()?.Trim() ?? "Unknown Disk";
                                string serial = drive["SerialNumber"]?.ToString()?.Trim() ?? string.Empty;
                                long size = Convert.ToInt64(drive["Size"]);
                                string type = drive["InterfaceType"]?.ToString() ?? "SATA";

                                var disk = new DiskInfo
                                {
                                    Index = index,
                                    Model = model,
                                    SerialNumber = serial,
                                    InterfaceType = type.Contains("USB", StringComparison.OrdinalIgnoreCase) ? "USB" : "HDD/SSD",
                                    TotalSize = size,
                                    HealthStatus = "Healthy"
                                };

                                list.Add(disk);
                                diskMap[index] = disk;
                            }
                            catch
                            {
                                // Skip individual failed drive parse
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore Win32_DiskDrive query failures
                }

                // 2. Query MSFT_PhysicalDisk to enrich with MediaType (SSD vs HDD), BusType, and HealthStatus
                try
                {
                    using (var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk"))
                    using (var collection = searcher.Get())
                    {
                        foreach (ManagementObject drive in collection)
                        {
                            try
                            {
                                int index = Convert.ToInt32(drive["DeviceId"]);
                                if (diskMap.TryGetValue(index, out var disk))
                                {
                                    ushort mediaType = Convert.ToUInt16(drive["MediaType"]); // 3 = HDD, 4 = SSD, 0 = Unspecified
                                    ushort busType = Convert.ToUInt16(drive["BusType"]); // 17 = NVMe, 8 = SATA SSD, 7 = USB, etc.
                                    ushort health = Convert.ToUInt16(drive["HealthStatus"]); // 0 = Healthy, 1 = Warning, 2 = Critical

                                    // Enrich InterfaceType
                                    if (busType == 17) disk.InterfaceType = "NVMe";
                                    else if (busType == 7) disk.InterfaceType = "USB";
                                    else if (mediaType == 4) disk.InterfaceType = "SSD";
                                    else if (mediaType == 3) disk.InterfaceType = "HDD";

                                    // Enrich HealthStatus
                                    string healthStr = "Healthy";
                                    if (health == 1) healthStr = "Warning";
                                    else if (health == 2) healthStr = "Critical";
                                    disk.HealthStatus = healthStr;
                                }
                            }
                            catch
                            {
                                // Skip enrichment for this item
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore MSFT_PhysicalDisk query failures (e.g., on Windows 7)
                }

                // 2b. Query MSFT_Disk for accurate PartitionStyle (1 = MBR, 2 = GPT, 0 = RAW)
                try
                {
                    using (var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT Number, PartitionStyle FROM MSFT_Disk"))
                    using (var collection = searcher.Get())
                    {
                        foreach (ManagementObject md in collection)
                        {
                            try
                            {
                                int number = Convert.ToInt32(md["Number"]);
                                if (diskMap.TryGetValue(number, out var disk))
                                {
                                    ushort style = Convert.ToUInt16(md["PartitionStyle"]);
                                    if (style == 1) disk.PartitionStyle = "MBR";
                                    else if (style == 2) disk.PartitionStyle = "GPT";
                                    else disk.PartitionStyle = "RAW";
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch
                {
                    // Ignore MSFT_Disk query failures
                }

                // Query Partitions and Drive Letters
                foreach (var disk in list)
                {
                    PopulatePartitions(disk);
                }

                // Sort by Index
                list.Sort((a, b) => a.Index.CompareTo(b.Index));
                return list;
            });

            // FALLBACK: If WMI failed to find any physical disks (common in minimal WinPE), query via diskpart
            if (disks == null || disks.Count == 0)
            {
                disks = await GetDisksViaDiskpartAsync();
            }

            return disks;
        }

        private async Task<List<DiskInfo>> GetDisksViaDiskpartAsync()
        {
            var disks = new List<DiskInfo>();
            try
            {
                string listScriptPath = Path.Combine(Path.GetTempPath(), "rotinaclone_listdisk_" + Guid.NewGuid().ToString("N") + ".txt");
                File.WriteAllText(listScriptPath, "list disk\r\n");
                
                var runResult = await PowerShellRunner.RunCommandAsync("diskpart.exe", $"/s \"{listScriptPath}\"", 15000);
                try { File.Delete(listScriptPath); } catch { }

                if (runResult.ExitCode != 0 || string.IsNullOrEmpty(runResult.Output))
                {
                    return disks;
                }

                var diskIndices = new List<(int Index, bool IsGpt, long EstimatedSize)>();
                var lines = runResult.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                
                foreach (var line in lines)
                {
                    string trimmed = line.Trim();
                    // Identify line indicating a disk, e.g. "Disk 0", "Disco 0"
                    if ((trimmed.StartsWith("Disk", StringComparison.OrdinalIgnoreCase) || 
                         trimmed.StartsWith("Disco", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.StartsWith("Disque", StringComparison.OrdinalIgnoreCase)) &&
                        !trimmed.Contains("###"))
                    {
                        var parts = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length > 1 && int.TryParse(parts[1], out int idx))
                        {
                            bool isGpt = trimmed.EndsWith("*");
                            
                            // Find size part (usually 3rd or 4th column depending on translation)
                            // "Disco 0    Online          931 GB      0 B        *" -> Parts: ["Disco", "0", "Online", "931", "GB", "0", "B", "*"]
                            // We can locate the GB/MB/TB unit
                            long sizeBytes = 0;
                            for (int i = 2; i < parts.Length - 1; i++)
                            {
                                string part = parts[i];
                                if (part.Equals("GB", StringComparison.OrdinalIgnoreCase) || 
                                    part.Equals("MB", StringComparison.OrdinalIgnoreCase) || 
                                    part.Equals("TB", StringComparison.OrdinalIgnoreCase) ||
                                    part.Equals("KB", StringComparison.OrdinalIgnoreCase) ||
                                    part.Equals("B", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (double.TryParse(parts[i - 1], out double num))
                                    {
                                        if (part.Equals("TB", StringComparison.OrdinalIgnoreCase)) sizeBytes = (long)(num * 1024 * 1024 * 1024 * 1024);
                                        else if (part.Equals("GB", StringComparison.OrdinalIgnoreCase)) sizeBytes = (long)(num * 1024 * 1024 * 1024);
                                        else if (part.Equals("MB", StringComparison.OrdinalIgnoreCase)) sizeBytes = (long)(num * 1024 * 1024);
                                        else if (part.Equals("KB", StringComparison.OrdinalIgnoreCase)) sizeBytes = (long)(num * 1024);
                                        else sizeBytes = (long)num;
                                    }
                                    break;
                                }
                            }

                            diskIndices.Add((idx, isGpt, sizeBytes));
                        }
                    }
                }

                foreach (var item in diskIndices)
                {
                    string detailScriptPath = Path.Combine(Path.GetTempPath(), $"rotinaclone_detaildisk_{item.Index}_" + Guid.NewGuid().ToString("N") + ".txt");
                    File.WriteAllText(detailScriptPath, $"select disk {item.Index}\r\ndetail disk\r\n");

                    var detailResult = await PowerShellRunner.RunCommandAsync("diskpart.exe", $"/s \"{detailScriptPath}\"", 15000);
                    try { File.Delete(detailScriptPath); } catch { }

                    if (detailResult.ExitCode != 0 || string.IsNullOrEmpty(detailResult.Output))
                    {
                        continue;
                    }

                    // Parse detail disk output
                    var disk = ParseDiskpartDetail(item.Index, detailResult.Output, item.IsGpt, item.EstimatedSize);
                    if (disk != null)
                    {
                        disks.Add(disk);
                    }
                }
            }
            catch
            {
                // Fallback catch all
            }

            disks.Sort((a, b) => a.Index.CompareTo(b.Index));
            return disks;
        }

        private DiskInfo ParseDiskpartDetail(int index, string output, bool isGpt, long estimatedSize)
        {
            var disk = new DiskInfo
            {
                Index = index,
                PartitionStyle = isGpt ? "GPT" : "MBR",
                TotalSize = estimatedSize,
                HealthStatus = "Healthy"
            };

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            
            // Model parsing: The line immediately following the selection line or the first lines containing product details.
            // Let's scan lines. The line after selection or first line without DiskPart version info.
            bool foundSelectionLine = false;
            string model = string.Empty;
            string busType = string.Empty;
            bool isBoot = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Contains("selected disk", StringComparison.OrdinalIgnoreCase) || 
                    line.Contains("disco selecionado", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("disco seleccionado", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("disque sélectionné", StringComparison.OrdinalIgnoreCase))
                {
                    foundSelectionLine = true;
                    // The next line is usually the model name
                    if (i + 1 < lines.Length)
                    {
                        model = lines[i + 1].Trim();
                    }
                    continue;
                }

                // If we didn't find selection line but have a line that starts with disk metadata, capture model
                if (string.IsNullOrEmpty(model) && i > 2 && !line.Contains("DiskPart", StringComparison.OrdinalIgnoreCase) && 
                    !line.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) && !line.Contains("Copyright", StringComparison.OrdinalIgnoreCase) &&
                    !line.StartsWith("Type", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("Tipo", StringComparison.OrdinalIgnoreCase) &&
                    !line.StartsWith("Disk ID", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("ID do disco", StringComparison.OrdinalIgnoreCase))
                {
                    model = line;
                }

                // Interface Type parsing
                // e.g. "Type   : NVMe", "Tipo   : NVMe", "Tipo   : USB", "Type   : SATA"
                if (line.StartsWith("Type", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Tipo", StringComparison.OrdinalIgnoreCase))
                {
                    int colonIdx = line.IndexOf(':');
                    if (colonIdx > 0 && colonIdx + 1 < line.Length)
                    {
                        busType = line.Substring(colonIdx + 1).Trim();
                    }
                }

                // Boot Disk parsing
                // e.g. "Boot Disk : Yes", "Disco de Arranque : Sim", "Disco de inicialização : Sim"
                if (line.Contains("Boot Disk", StringComparison.OrdinalIgnoreCase) || 
                    line.Contains("Disco de Arranque", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Disco de inicialização", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Disco de inicializa", StringComparison.OrdinalIgnoreCase))
                {
                    int colonIdx = line.IndexOf(':');
                    if (colonIdx > 0 && colonIdx + 1 < line.Length)
                    {
                        string val = line.Substring(colonIdx + 1).Trim();
                        if (val.Equals("Yes", StringComparison.OrdinalIgnoreCase) || 
                            val.Equals("Sim", StringComparison.OrdinalIgnoreCase) || 
                            val.Equals("True", StringComparison.OrdinalIgnoreCase))
                        {
                            isBoot = true;
                        }
                    }
                }
            }

            disk.Model = string.IsNullOrEmpty(model) ? $"Disk {index}" : model;
            disk.IsSystemDisk = isBoot;
            
            // Enrich InterfaceType
            if (busType.Contains("USB", StringComparison.OrdinalIgnoreCase)) disk.InterfaceType = "USB";
            else if (busType.Contains("NVMe", StringComparison.OrdinalIgnoreCase)) disk.InterfaceType = "NVMe";
            else if (busType.Contains("SATA", StringComparison.OrdinalIgnoreCase) || busType.Contains("RAID", StringComparison.OrdinalIgnoreCase)) disk.InterfaceType = "HDD/SSD";
            else disk.InterfaceType = "HDD/SSD";

            // Parse volumes/partitions table
            bool insideVolumes = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (insideVolumes)
                {
                    if (line.StartsWith("---") || string.IsNullOrEmpty(line)) continue;
                    
                    if (line.Contains("DiskPart", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Disk") || line.StartsWith("Disco"))
                    {
                        break;
                    }

                    // Parse volume line
                    var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4 && parts[0].Equals("Volume", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(parts[1], out int volIdx))
                        {
                            string letter = string.Empty;
                            int fsIdx = 3;
                            if (parts[2].Length == 1 && char.IsLetter(parts[2][0]))
                            {
                                letter = parts[2];
                                fsIdx = 4;
                            }
                            else
                            {
                                fsIdx = 3;
                            }

                            int foundFsIdx = -1;
                            string[] commonFs = { "NTFS", "FAT32", "exFAT", "FAT", "ReFS", "RAW" };
                            for (int p = 2; p < parts.Length; p++)
                            {
                                foreach (var fs in commonFs)
                                {
                                    if (parts[p].Equals(fs, StringComparison.OrdinalIgnoreCase))
                                    {
                                        foundFsIdx = p;
                                        break;
                                    }
                                }
                                if (foundFsIdx != -1) break;
                            }

                            string label = "Volume";
                            string fileSystem = "RAW";
                            if (foundFsIdx != -1)
                            {
                                fileSystem = parts[foundFsIdx];
                                int labelStart = string.IsNullOrEmpty(letter) ? 2 : 3;
                                if (foundFsIdx > labelStart)
                                {
                                    label = string.Join(" ", parts, labelStart, foundFsIdx - labelStart);
                                }
                                else
                                {
                                    label = string.Empty;
                                }
                            }

                            long volSizeBytes = 0;
                            int sizeUnitIdx = -1;
                            for (int p = parts.Length - 1; p >= 0; p--)
                            {
                                string pStr = parts[p];
                                if (pStr.Equals("B", StringComparison.OrdinalIgnoreCase) || 
                                    pStr.Equals("KB", StringComparison.OrdinalIgnoreCase) || 
                                    pStr.Equals("MB", StringComparison.OrdinalIgnoreCase) || 
                                    pStr.Equals("GB", StringComparison.OrdinalIgnoreCase) || 
                                    pStr.Equals("TB", StringComparison.OrdinalIgnoreCase))
                                {
                                    sizeUnitIdx = p;
                                    break;
                                }
                            }

                            if (sizeUnitIdx > 0 && double.TryParse(parts[sizeUnitIdx - 1], out double num))
                            {
                                string unit = parts[sizeUnitIdx].ToUpper();
                                if (unit.StartsWith("TB")) volSizeBytes = (long)(num * 1024 * 1024 * 1024 * 1024);
                                else if (unit.StartsWith("GB")) volSizeBytes = (long)(num * 1024 * 1024 * 1024);
                                else if (unit.StartsWith("MB")) volSizeBytes = (long)(num * 1024 * 1024);
                                else if (unit.StartsWith("KB")) volSizeBytes = (long)(num * 1024);
                                else volSizeBytes = (long)num;
                            }

                            bool isSystemVol = false;
                            if (letter.Equals("C", StringComparison.OrdinalIgnoreCase) || isBoot)
                            {
                                isSystemVol = true;
                            }
                            
                            string info = parts[parts.Length - 1];
                            if (info.Equals("Boot", StringComparison.OrdinalIgnoreCase) || 
                                info.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                                info.Equals("Sistema", StringComparison.OrdinalIgnoreCase) ||
                                info.Equals("Arranque", StringComparison.OrdinalIgnoreCase) ||
                                info.Equals("Inicialização", StringComparison.OrdinalIgnoreCase))
                            {
                                isSystemVol = true;
                            }

                            var partition = new PartitionInfo
                            {
                                Index = volIdx,
                                Name = string.IsNullOrEmpty(label) ? $"Volume {volIdx}" : label,
                                DriveLetter = string.IsNullOrEmpty(letter) ? string.Empty : letter + ":",
                                FileSystem = fileSystem,
                                TotalSize = volSizeBytes,
                                UsedSize = volSizeBytes,
                                FreeSize = 0,
                                IsSystem = isSystemVol,
                                StartOffset = volIdx * 1024L * 1024 * 1024,
                                PartitionType = "Primary"
                            };

                            disk.Partitions.Add(partition);
                        }
                    }
                }
                else
                {
                    if (line.StartsWith("Volume") && (line.Contains("###") || line.Contains("Ltr") || line.Contains("Label") || line.Contains("Etiqueta")))
                    {
                        insideVolumes = true;
                    }
                }
            }

            return disk;
        }

        private void PopulatePartitions(DiskInfo disk)
        {
            try
            {
                // Fallback partition layout style (GPT/MBR) only if MSFT_Disk did not set it
                if (string.IsNullOrEmpty(disk.PartitionStyle) || disk.PartitionStyle == "RAW")
                {
                    using (var searcher = new ManagementObjectSearcher($"SELECT Signature FROM Win32_DiskDrive WHERE Index = {disk.Index}"))
                    using (var collection = searcher.Get())
                    {
                        foreach (ManagementObject drive in collection)
                        {
                            var signature = drive["Signature"];
                            if (signature != null)
                            {
                                disk.PartitionStyle = Convert.ToInt64(signature) != 0 ? "MBR" : "GPT";
                            }
                        }
                    }
                }

                // Get partitions on this disk
                string query = $"SELECT * FROM Win32_DiskPartition WHERE DiskIndex = {disk.Index}";
                using (var searcher = new ManagementObjectSearcher(query))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject part in collection)
                    {
                        try
                        {
                            int index = Convert.ToInt32(part["Index"]);
                            string rawWmiName = part["Name"]?.ToString() ?? string.Empty;
                            string rawPartType = part["Type"]?.ToString() ?? string.Empty;
                            long size = Convert.ToInt64(part["Size"]);
                            long offset = Convert.ToInt64(part["StartingOffset"]);
                            bool bootable = Convert.ToBoolean(part["BootPartition"]);
                            bool primary = Convert.ToBoolean(part["PrimaryPartition"]);

                            string driveLetter = string.Empty;
                            string volumeLabel = string.Empty;
                            string fileSystem = "RAW";
                            long freeSpace = 0;
                            long usedSpace = size;

                            // Associate Partition with Logical Disk to get Drive Letter, Volume Label, and Filesystem info
                            string assocQuery = $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{part["DeviceID"]}'}} WHERE AssocClass = Win32_LogicalDiskToPartition";
                            using (var assocSearcher = new ManagementObjectSearcher(assocQuery))
                            using (var logicalDisks = assocSearcher.Get())
                            {
                                foreach (ManagementObject ld in logicalDisks)
                                {
                                    driveLetter = ld["DeviceID"]?.ToString() ?? string.Empty; // e.g. C:
                                    volumeLabel = ld["VolumeName"]?.ToString()?.Trim() ?? string.Empty;
                                    fileSystem = ld["FileSystem"]?.ToString() ?? "RAW";
                                    freeSpace = Convert.ToInt64(ld["FreeSpace"]);
                                    usedSpace = Math.Max(0, size - freeSpace);

                                    if (string.IsNullOrEmpty(volumeLabel) && !string.IsNullOrEmpty(driveLetter))
                                    {
                                        try
                                        {
                                            var di = new DriveInfo(driveLetter);
                                            if (di.IsReady && !string.IsNullOrWhiteSpace(di.VolumeLabel))
                                            {
                                                volumeLabel = di.VolumeLabel.Trim();
                                            }
                                        }
                                        catch { }
                                    }

                                    if (driveLetter.Equals("C:", StringComparison.OrdinalIgnoreCase))
                                    {
                                        disk.IsSystemDisk = true;
                                    }
                                }
                            }

                            string friendlyPartType = ClassifyPartitionType(rawPartType, primary, fileSystem, driveLetter);
                            string friendlyName = ResolveFriendlyPartitionName(volumeLabel, driveLetter, friendlyPartType, rawWmiName, index);

                            var partition = new PartitionInfo
                            {
                                Index = index,
                                Name = friendlyName,
                                DriveLetter = driveLetter,
                                FileSystem = fileSystem,
                                TotalSize = size,
                                UsedSize = usedSpace,
                                FreeSize = freeSpace,
                                IsSystem = bootable || driveLetter.Equals("C:", StringComparison.OrdinalIgnoreCase) || friendlyPartType == "EFI",
                                StartOffset = offset,
                                PartitionType = friendlyPartType
                            };

                            disk.Partitions.Add(partition);
                        }
                        catch
                        {
                            // Ignore
                        }
                    }
                }

                // Sort partitions by offset
                disk.Partitions.Sort((a, b) => a.StartOffset.CompareTo(b.StartOffset));
            }
            catch
            {
                // Ignore
            }
        }

        private static string ClassifyPartitionType(string rawPartType, bool primary, string fileSystem, string driveLetter)
        {
            if (rawPartType.Contains("System", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(driveLetter))
                return "EFI";
            if (rawPartType.Contains("Recovery", StringComparison.OrdinalIgnoreCase))
                return "Recovery";
            if (rawPartType.Contains("Reserved", StringComparison.OrdinalIgnoreCase))
                return "MSR";
            if (string.IsNullOrEmpty(driveLetter) && fileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                return "EFI";
            return primary ? "Primary" : "Extended";
        }

        private static string ResolveFriendlyPartitionName(string volumeLabel, string driveLetter, string partitionType, string rawWmiName, int index)
        {
            if (!string.IsNullOrWhiteSpace(volumeLabel))
                return volumeLabel.Trim();

            if (!string.IsNullOrWhiteSpace(driveLetter))
                return "Disco Local";

            if (partitionType.Equals("EFI", StringComparison.OrdinalIgnoreCase))
                return "Sistema EFI";
            if (partitionType.Equals("Recovery", StringComparison.OrdinalIgnoreCase))
                return "Recuperação";
            if (partitionType.Equals("MSR", StringComparison.OrdinalIgnoreCase))
                return "Reservado (MSR)";

            // Never expose raw WMI device strings like "Disco #0, Partição #1" or "Disk #0, Partition #1"
            if (!string.IsNullOrWhiteSpace(rawWmiName) &&
                !rawWmiName.Contains("#", StringComparison.Ordinal))
            {
                return rawWmiName.Trim();
            }

            return $"Partição {index + 1}";
        }

        public Task<DiskInfo?> GetDiskDetailsAsync(int index)
        {
            return Task.Run(async () =>
            {
                var disks = await GetDisksAsync();
                return disks.Find(d => d.Index == index);
            });
        }

        public Task RefreshDisksAsync()
        {
            return Task.CompletedTask;
        }

        public bool IsUefiBoot()
        {
            return BootEnvironmentHelper.IsUefiBoot();
        }

        public BootMode GetSystemBootMode()
        {
            return BootEnvironmentHelper.GetCurrentBootMode();
        }

        public string GetOperatingSystemName()
        {
            try
            {
                var productName = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName", "Windows")?.ToString() ?? "Windows";
                var displayVersion = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion", "")?.ToString() ?? "";
                var buildStr = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0")?.ToString() ?? "0";

                // Windows 11 (Build >= 22000) still reports "Windows 10" in ProductName registry key
                if (int.TryParse(buildStr, out int build) && build >= 22000 && productName.Contains("Windows 10", StringComparison.OrdinalIgnoreCase))
                {
                    productName = productName.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
                }

                return $"{productName} {displayVersion}".Trim();
            }
            catch
            {
                return Environment.OSVersion.ToString();
            }
        }
    }
}
