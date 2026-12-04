using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RotinaClone.Domain.Models;

namespace RotinaClone.Infrastructure.Native
{
    public static class BootEnvironmentHelper
    {
        private const int ERROR_INVALID_FUNCTION = 1;

        /// <summary>
        /// Reliably detects whether Windows is currently booted in UEFI or CSM (Legacy BIOS) mode.
        /// Works on regular Windows 8/10/11 as well as WinPE.
        /// </summary>
        public static bool IsUefiBoot()
        {
            // 1. Primary: Official Win32 GetFirmwareType API (Windows 8/10/11/Server/WinPE)
            try
            {
                if (DiskWin32.GetFirmwareType(out var firmwareType))
                {
                    if (firmwareType == DiskWin32.FIRMWARE_TYPE.FirmwareTypeUefi)
                        return true;
                    if (firmwareType == DiskWin32.FIRMWARE_TYPE.FirmwareTypeBios)
                        return false;
                }
            }
            catch
            {
                // Fall through to secondary checks
            }

            // 2. Secondary: WinPE registry value (HKLM\System\CurrentControlSet\Control\PEFirmwareType)
            // 1 = BIOS (CSM), 2 = UEFI
            try
            {
                var value = Registry.GetValue(@"HKEY_LOCAL_MACHINE\System\CurrentControlSet\Control", "PEFirmwareType", null);
                if (value != null)
                {
                    int type = Convert.ToInt32(value);
                    if (type == 2) return true;
                    if (type == 1) return false;
                }
            }
            catch
            {
                // Fall through to tertiary check
            }

            // 3. Tertiary: GetFirmwareEnvironmentVariable probe
            // On Legacy BIOS/CSM systems, this returns 0 with ERROR_INVALID_FUNCTION (1).
            try
            {
                DiskWin32.GetFirmwareEnvironmentVariable("", "{00000000-0000-0000-0000-000000000000}", IntPtr.Zero, 0);
                int lastError = Marshal.GetLastWin32Error();
                return lastError != ERROR_INVALID_FUNCTION;
            }
            catch
            {
                return false;
            }
        }

        public static BootMode GetCurrentBootMode()
        {
            return IsUefiBoot() ? BootMode.Uefi : BootMode.Csm;
        }

        /// <summary>
        /// Resolves BootMode.Auto to the actual running Windows boot mode (UEFI or CSM).
        /// </summary>
        public static BootMode ResolveBootMode(BootMode requestedMode)
        {
            return requestedMode == BootMode.Auto ? GetCurrentBootMode() : requestedMode;
        }

        public static string GetBootModeDisplayName(BootMode mode)
        {
            return mode switch
            {
                BootMode.Uefi => "UEFI (GPT)",
                BootMode.Csm => "CSM / Legacy BIOS (MBR)",
                _ => $"Automático ({GetBootModeDisplayName(GetCurrentBootMode())})"
            };
        }
    }
}
