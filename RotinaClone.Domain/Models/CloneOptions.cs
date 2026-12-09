using System.Collections.Generic;

namespace RotinaClone.Domain.Models
{
    public class CloneOptions
    {
        public int SourceDiskIndex { get; set; } = -1;
        public int DestinationDiskIndex { get; set; } = -1;

        // Selective partition cloning: empty lists = clone all partitions on source disk
        public List<int> SelectedPartitionIndices { get; set; } = new List<int>();
        public List<string> SelectedDriveLetters { get; set; } = new List<string>();

        public bool HasSelectivePartitions =>
            (SelectedDriveLetters != null && SelectedDriveLetters.Count > 0) ||
            (SelectedPartitionIndices != null && SelectedPartitionIndices.Count > 0);
        
        // True = Copy all sectors, False = Copy only used sectors
        public bool IsSectorBySector { get; set; } = false;
        public bool IsIntelligent { get; set; } = true;
        
        // Auto-scale partition boundaries if source and target have different sizes
        public bool ResizePartitions { get; set; } = true;

        // Boot mode for destination disk: Auto (follow current Windows boot), UEFI (GPT), or CSM (MBR/Legacy BIOS)
        public BootMode TargetBootMode { get; set; } = BootMode.Auto;
        
        // Volume Shadow Copy Service for live hot-cloning
        public bool UseVss { get; set; } = true;
        
        // Auto-align sectors on 4K boundaries (highly recommended for SSDs)
        public bool Align4K { get; set; } = true;

        // Post-clone integrity verification via SHA-256 block hashing
        public bool VerifyIntegrity { get; set; } = true;

        // Simulation mode (read only, do not write sectors)
        public bool IsSimulation { get; set; } = true;
    }
}
