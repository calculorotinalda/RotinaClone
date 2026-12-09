using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RotinaClone.Domain.Models;

namespace RotinaClone.Application.Cloning
{
    public class SourcePartitionSpec
    {
        public int PartitionIndex { get; set; } = -1;
        public string DriveLetter { get; set; } = string.Empty; // e.g. "C:"
        public string Label { get; set; } = string.Empty;
        public string FileSystem { get; set; } = "NTFS";
        public long OriginalSizeBytes { get; set; }
        public long UsedSizeBytes { get; set; }
        public bool IsWindowsOs { get; set; }
    }

    public class TargetPartitionPlan
    {
        public SourcePartitionSpec Source { get; set; } = new SourcePartitionSpec();
        public long TargetSizeBytes { get; set; }
        public long TargetSizeMB => Math.Max(64, TargetSizeBytes / (1024L * 1024L));
        public bool UseRemainingSpace { get; set; }
        public string AssignedTempLetter { get; set; } = string.Empty; // e.g. "T"
        public string CleanLabel { get; set; } = string.Empty;
    }

    public class DiskLayoutPlan
    {
        public BootMode ResolvedBootMode { get; set; }
        public string PartitionStyle => ResolvedBootMode == BootMode.Uefi ? "GPT" : "MBR";
        public bool IsWindowsDisk { get; set; }
        public bool ResizePartitions { get; set; }
        public long DestinationDiskBytes { get; set; }
        public long BootOverheadBytes { get; set; }
        public string BootPartitionTempLetter { get; set; } = string.Empty; // EFI (UEFI) or System Reserved (CSM)
        public List<TargetPartitionPlan> DataPartitions { get; set; } = new List<TargetPartitionPlan>();
        public bool IsValid { get; set; } = true;
        public string ValidationError { get; set; } = string.Empty;
    }

    public static class PartitionLayoutPlanner
    {
        public const long EfiPartitionSizeMB = 260;
        public const long MsrPartitionSizeMB = 16;
        public const long CsmSystemReservedSizeMB = 500;
        public const long AlignmentSafetyMarginMB = 16;
        private const long MiB = 1024L * 1024L;

        /// <summary>
        /// Filters source partitions according to CloneOptions selective partition selection.
        /// When no specific partitions are selected, returns all partitions (full disk clone).
        /// </summary>
        public static List<SourcePartitionSpec> FilterSelectedPartitions(
            List<SourcePartitionSpec> allPartitions,
            CloneOptions options)
        {
            if (allPartitions == null || allPartitions.Count == 0)
                return new List<SourcePartitionSpec>();

            if (options == null || !options.HasSelectivePartitions)
                return new List<SourcePartitionSpec>(allPartitions);

            var normalizedLetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (options.SelectedDriveLetters != null)
            {
                foreach (var l in options.SelectedDriveLetters)
                {
                    if (!string.IsNullOrWhiteSpace(l))
                    {
                        string clean = l.Trim().TrimEnd('\\', ':') + ":";
                        normalizedLetters.Add(clean);
                    }
                }
            }

            var indexSet = new HashSet<int>(options.SelectedPartitionIndices ?? new List<int>());

            return allPartitions.Where(p =>
            {
                if (p.PartitionIndex >= 0 && indexSet.Contains(p.PartitionIndex))
                    return true;

                if (!string.IsNullOrWhiteSpace(p.DriveLetter))
                {
                    string norm = p.DriveLetter.Trim().TrimEnd('\\', ':') + ":";
                    if (normalizedLetters.Contains(norm))
                        return true;
                }

                return false;
            }).ToList();
        }

        public static DiskLayoutPlan BuildPlan(
            List<SourcePartitionSpec> sourcePartitions,
            long destinationDiskBytes,
            BootMode resolvedBootMode,
            bool resizePartitions,
            bool isWindowsDisk)
        {
            if (resolvedBootMode == BootMode.Auto)
            {
                resolvedBootMode = BootMode.Uefi;
            }

            var plan = new DiskLayoutPlan
            {
                ResolvedBootMode = resolvedBootMode,
                IsWindowsDisk = isWindowsDisk,
                ResizePartitions = resizePartitions,
                DestinationDiskBytes = destinationDiskBytes
            };

            if (sourcePartitions == null || sourcePartitions.Count == 0)
            {
                plan.IsValid = false;
                plan.ValidationError = "Nenhuma partição de origem foi encontrada para clonar.";
                return plan;
            }

            long bootOverheadMB = AlignmentSafetyMarginMB;
            if (isWindowsDisk)
            {
                bootOverheadMB += resolvedBootMode == BootMode.Uefi
                    ? (EfiPartitionSizeMB + MsrPartitionSizeMB)
                    : CsmSystemReservedSizeMB;
            }

            plan.BootOverheadBytes = bootOverheadMB * MiB;
            long availableDataBytes = destinationDiskBytes - plan.BootOverheadBytes;

            if (availableDataBytes <= 256 * MiB)
            {
                plan.IsValid = false;
                plan.ValidationError = "O disco de destino é demasiado pequeno para receber as partições de arranque e de dados.";
                return plan;
            }

            // Verify used space fits on destination disk
            long totalUsedBytes = sourcePartitions.Sum(p => Math.Max(0, p.UsedSizeBytes));
            long minRequiredBytes = totalUsedBytes + (sourcePartitions.Count * 128L * MiB);
            if (totalUsedBytes > 0 && minRequiredBytes > availableDataBytes)
            {
                plan.IsValid = false;
                plan.ValidationError = $"Espaço insuficiente no disco de destino. Dados utilizados: {totalUsedBytes / (1024.0 * 1024.0 * 1024.0):F1} GB; disponível no destino: {availableDataBytes / (1024.0 * 1024.0 * 1024.0):F1} GB.";
                return plan;
            }

            // Order partitions so Windows OS partition is first (standard Windows layout)
            var orderedSources = sourcePartitions
                .OrderByDescending(p => p.IsWindowsOs)
                .ToList();

            long totalOriginalDataBytes = orderedSources.Sum(p => Math.Max(p.OriginalSizeBytes, 64 * MiB));

            if (resizePartitions)
            {
                if (orderedSources.Count == 1)
                {
                    var src = orderedSources[0];
                    plan.DataPartitions.Add(new TargetPartitionPlan
                    {
                        Source = src,
                        TargetSizeBytes = availableDataBytes,
                        UseRemainingSpace = true,
                        CleanLabel = SanitizeVolumeLabel(src.Label, src.FileSystem)
                    });
                }
                else
                {
                    // Proportional auto-resize across all data partitions, ensuring minimum used-space floor
                    long allocated = 0;
                    double scale = (double)availableDataBytes / Math.Max(1, totalOriginalDataBytes);

                    for (int i = 0; i < orderedSources.Count; i++)
                    {
                        var src = orderedSources[i];
                        bool isLast = i == orderedSources.Count - 1;
                        long targetBytes;

                        if (isLast)
                        {
                            targetBytes = Math.Max(64 * MiB, availableDataBytes - allocated);
                        }
                        else
                        {
                            long proportional = (long)(src.OriginalSizeBytes * scale);
                            long minSafe = Math.Max(256 * MiB, (long)(src.UsedSizeBytes * 1.15) + (128 * MiB));
                            long maxAllowedForThis = availableDataBytes - allocated - ((orderedSources.Count - 1 - i) * 256 * MiB);
                            targetBytes = Math.Clamp(Math.Max(proportional, minSafe), 64 * MiB, Math.Max(64 * MiB, maxAllowedForThis));
                            // Align to 1 MiB boundary
                            targetBytes = (targetBytes / MiB) * MiB;
                            allocated += targetBytes;
                        }

                        plan.DataPartitions.Add(new TargetPartitionPlan
                        {
                            Source = src,
                            TargetSizeBytes = targetBytes,
                            UseRemainingSpace = isLast,
                            CleanLabel = SanitizeVolumeLabel(src.Label, src.FileSystem)
                        });
                    }
                }
            }
            else
            {
                // Preserve original partition sizes (do not expand to fill extra disk space)
                long remaining = availableDataBytes;
                for (int i = 0; i < orderedSources.Count; i++)
                {
                    var src = orderedSources[i];
                    long desiredBytes = Math.Max(64 * MiB, src.OriginalSizeBytes);
                    if (desiredBytes > remaining)
                    {
                        // If source partition exceeds remaining destination space, cap to remaining if used data fits
                        if (src.UsedSizeBytes + (128 * MiB) <= remaining)
                        {
                            desiredBytes = remaining;
                        }
                        else
                        {
                            plan.IsValid = false;
                            plan.ValidationError = $"A partição {src.DriveLetter} ({desiredBytes / (1024.0 * 1024.0 * 1024.0):F1} GB) excede o espaço do disco de destino sem auto-ajuste ativo.";
                            return plan;
                        }
                    }

                    bool useAllRemaining = (desiredBytes >= remaining - (4 * MiB));
                    remaining -= desiredBytes;

                    plan.DataPartitions.Add(new TargetPartitionPlan
                    {
                        Source = src,
                        TargetSizeBytes = desiredBytes,
                        UseRemainingSpace = useAllRemaining,
                        CleanLabel = SanitizeVolumeLabel(src.Label, src.FileSystem)
                    });
                }
            }

            return plan;
        }

        public static string GenerateDiskpartScript(int destinationDiskIndex, DiskLayoutPlan plan, bool align4K = true)
        {
            var sb = new StringBuilder();
            string alignParam = align4K ? " align=1024" : string.Empty;

            sb.AppendLine($"select disk {destinationDiskIndex}");
            sb.AppendLine("clean");
            sb.AppendLine($"convert {plan.PartitionStyle.ToLowerInvariant()}");

            if (plan.IsWindowsDisk)
            {
                if (plan.ResolvedBootMode == BootMode.Uefi)
                {
                    // UEFI (GPT) layout: EFI System Partition (260MB FAT32) + MSR (16MB)
                    sb.AppendLine($"create partition efi size={EfiPartitionSizeMB}");
                    sb.AppendLine("format quick fs=fat32 label=\"System\"");
                    if (!string.IsNullOrEmpty(plan.BootPartitionTempLetter))
                    {
                        sb.AppendLine($"assign letter={plan.BootPartitionTempLetter}");
                    }
                    sb.AppendLine($"create partition msr size={MsrPartitionSizeMB}");
                }
                else
                {
                    // CSM / Legacy BIOS (MBR) layout: Active System Reserved partition (500MB NTFS)
                    sb.AppendLine($"create partition primary size={CsmSystemReservedSizeMB}{alignParam}");
                    sb.AppendLine("format quick fs=ntfs label=\"System Reserved\"");
                    sb.AppendLine("active");
                    if (!string.IsNullOrEmpty(plan.BootPartitionTempLetter))
                    {
                        sb.AppendLine($"assign letter={plan.BootPartitionTempLetter}");
                    }
                }
            }

            for (int i = 0; i < plan.DataPartitions.Count; i++)
            {
                var part = plan.DataPartitions[i];
                string fs = NormalizeFileSystem(part.Source.FileSystem);

                if (part.UseRemainingSpace)
                {
                    sb.AppendLine($"create partition primary{alignParam}");
                }
                else
                {
                    sb.AppendLine($"create partition primary size={part.TargetSizeMB}{alignParam}");
                }

                string labelArg = string.IsNullOrEmpty(part.CleanLabel) ? string.Empty : $" label=\"{part.CleanLabel}\"";
                sb.AppendLine($"format quick fs={fs}{labelArg}");

                if (!string.IsNullOrEmpty(part.AssignedTempLetter))
                {
                    sb.AppendLine($"assign letter={part.AssignedTempLetter}");
                }
                else
                {
                    sb.AppendLine("assign");
                }
            }

            return sb.ToString();
        }

        public static string SanitizeVolumeLabel(string? label, string fileSystem)
        {
            if (string.IsNullOrWhiteSpace(label))
                return string.Empty;

            // Remove quotes and invalid filesystem label characters
            var clean = label.Replace("\"", "").Replace("\\", "").Replace("/", "").Trim();
            int maxLen = fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) ? 11 : 32;
            if (clean.Length > maxLen)
            {
                clean = clean.Substring(0, maxLen).Trim();
            }
            return clean;
        }

        private static string NormalizeFileSystem(string? fs)
        {
            if (string.IsNullOrWhiteSpace(fs)) return "ntfs";
            string lower = fs.Trim().ToLowerInvariant();
            if (lower == "ntfs" || lower == "fat32" || lower == "exfat") return lower;
            return "ntfs";
        }
    }
}
