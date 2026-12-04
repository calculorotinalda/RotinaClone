namespace RotinaClone.Domain.Models
{
    public enum BootMode
    {
        /// <summary>
        /// Automatically matches the active Windows boot environment (UEFI -> GPT/EFI, CSM -> MBR/BIOS).
        /// </summary>
        Auto = 0,

        /// <summary>
        /// Forces UEFI boot mode (GPT partition table + EFI System Partition + MSR + bcdboot /f UEFI).
        /// </summary>
        Uefi = 1,

        /// <summary>
        /// Forces Legacy BIOS / CSM boot mode (MBR partition table + active boot partition + bcdboot /f BIOS).
        /// </summary>
        Csm = 2
    }
}
