using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace RotinaClone.App.Helpers
{
    public static class ResolutionHelper
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public short dmLogPixels;
            public short dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        private const int DM_BITSPERPEL = 0x00040000;
        private const int DM_PELSWIDTH = 0x00080000;
        private const int DM_PELSHEIGHT = 0x00100000;
        private const int DM_DISPLAYFREQUENCY = 0x00400000;

        private const int ENUM_CURRENT_SETTINGS = -1;
        private const int ENUM_REGISTRY_SETTINGS = -2;
        private const int EDS_RAWMODE = 0x00000002;
        private const int CDS_TEST = 0x00000002;
        private const int DISP_CHANGE_SUCCESSFUL = 0;

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern bool EnumDisplaySettingsEx(string? deviceName, int modeNum, ref DEVMODE devMode, int dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern int ChangeDisplaySettings(ref DEVMODE devMode, int flags);

        public static bool IsWinPeEnvironment()
        {
            try
            {
                string systemDir = Environment.SystemDirectory;
                return !string.IsNullOrEmpty(systemDir) &&
                       string.Equals(Path.GetPathRoot(systemDir), @"X:\", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static void SetOptimalResolution()
        {
            try
            {
                // Only change display mode when running in WinPE (X:\); never alter resolution on host Windows
                if (!IsWinPeEnvironment())
                {
                    return;
                }

                DEVMODE currentMode = CreateDevMode();
                if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref currentMode))
                {
                    LogHelper.AppendLog("[ResolutionHelper] Falha ao obter resolução atual.");
                    return;
                }

                LogHelper.AppendLog($"[ResolutionHelper] Resolução atual: {currentMode.dmPelsWidth}x{currentMode.dmPelsHeight} @ {currentMode.dmDisplayFrequency}Hz ({currentMode.dmBitsPerPel} bits)");

                // Collect all supported modes (standard first, then raw mode fallback for Ventoy/VESA/BasicDisplay)
                var allModes = EnumerateModes(0);
                if (allModes.Count <= 1)
                {
                    var rawModes = EnumerateModes(EDS_RAWMODE);
                    foreach (var rm in rawModes)
                    {
                        if (!allModes.Any(m => m.dmPelsWidth == rm.dmPelsWidth && m.dmPelsHeight == rm.dmPelsHeight && m.dmBitsPerPel == rm.dmBitsPerPel))
                        {
                            allModes.Add(rm);
                        }
                    }
                }

                // Include registry preferred mode if reported
                DEVMODE regMode = CreateDevMode();
                if (EnumDisplaySettings(null, ENUM_REGISTRY_SETTINGS, ref regMode) &&
                    regMode.dmPelsWidth >= 800 && regMode.dmPelsHeight >= 600)
                {
                    allModes.Add(regMode);
                }

                if (allModes.Count == 0)
                {
                    LogHelper.AppendLog("[ResolutionHelper] Nenhum modo alternativo reportado pelo controlador de vídeo; a interface irá adaptar-se automaticamente à resolução atual.");
                    return;
                }

                // Filter reasonable modes (up to 4K 3840x2160, at least 800x600 and >= 16bpp)
                var validModes = allModes
                    .Where(m => m.dmPelsWidth >= 800 && m.dmPelsHeight >= 600 &&
                                m.dmPelsWidth <= 3840 && m.dmPelsHeight <= 2160 &&
                                m.dmBitsPerPel >= 16)
                    .ToList();

                if (validModes.Count == 0)
                {
                    return;
                }

                // Prefer highest color depth (32bpp > 24bpp > 16bpp) and highest native resolution (pixel area),
                // picking each unique (Width, Height) with its best bpp & refresh rate (~60Hz preferred).
                var candidates = validModes
                    .GroupBy(m => (m.dmPelsWidth, m.dmPelsHeight))
                    .Select(g => g
                        .OrderByDescending(m => m.dmBitsPerPel)
                        .ThenBy(m => m.dmDisplayFrequency == 60 ? 0 : (m.dmDisplayFrequency > 0 ? Math.Abs(m.dmDisplayFrequency - 60) + 1 : 999))
                        .First())
                    .OrderByDescending(m => (long)m.dmPelsWidth * m.dmPelsHeight)
                    .ThenByDescending(m => m.dmBitsPerPel)
                    .ToList();

                long currentPixels = (long)currentMode.dmPelsWidth * currentMode.dmPelsHeight;
                var topCandidate = candidates[0];
                long topPixels = (long)topCandidate.dmPelsWidth * topCandidate.dmPelsHeight;

                LogHelper.AppendLog($"[ResolutionHelper] Modos detetados ({candidates.Count}): {string.Join(", ", candidates.Take(8).Select(c => $"{c.dmPelsWidth}x{c.dmPelsHeight}@{c.dmBitsPerPel}b"))}");

                // If current resolution is already equal or larger than best detected mode (e.g. bcdedit highestmode already set native resolution), keep it
                if (currentPixels >= topPixels && currentMode.dmBitsPerPel >= topCandidate.dmBitsPerPel)
                {
                    LogHelper.AppendLog("[ResolutionHelper] A resolução atual já corresponde à máxima suportada pelo monitor.");
                    return;
                }

                // Try candidates from highest native resolution downwards until one applies cleanly
                foreach (var candidate in candidates)
                {
                    long candPixels = (long)candidate.dmPelsWidth * candidate.dmPelsHeight;
                    if (candPixels <= currentPixels && candidate.dmBitsPerPel <= currentMode.dmBitsPerPel)
                    {
                        break;
                    }

                    if (TryApplyMode(candidate))
                    {
                        LogHelper.AppendLog($"[ResolutionHelper] Resolução ajustada com sucesso para: {candidate.dmPelsWidth}x{candidate.dmPelsHeight} ({candidate.dmBitsPerPel} bits)");
                        return;
                    }
                }

                LogHelper.AppendLog("[ResolutionHelper] O driver de vídeo manteve a resolução de arranque; o dimensionamento automático da janela irá ajustar a interface ao monitor.");
            }
            catch (Exception ex)
            {
                LogHelper.AppendLog($"[ResolutionHelper] Erro ao ajustar resolução: {ex.Message}");
            }
        }

        private static bool TryApplyMode(DEVMODE target)
        {
            // First try without forcing refresh rate (most reliable on WinPE BasicDisplay / Ventoy GOP / VESA)
            var modeNoFreq = target;
            modeNoFreq.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL;
            if (ChangeDisplaySettings(ref modeNoFreq, CDS_TEST) == DISP_CHANGE_SUCCESSFUL &&
                ChangeDisplaySettings(ref modeNoFreq, 0) == DISP_CHANGE_SUCCESSFUL)
            {
                return true;
            }

            // Fallback: try width + height only
            var modeSizeOnly = target;
            modeSizeOnly.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;
            if (ChangeDisplaySettings(ref modeSizeOnly, CDS_TEST) == DISP_CHANGE_SUCCESSFUL &&
                ChangeDisplaySettings(ref modeSizeOnly, 0) == DISP_CHANGE_SUCCESSFUL)
            {
                return true;
            }

            // Fallback: try with explicit frequency if present
            if (target.dmDisplayFrequency > 0)
            {
                var modeWithFreq = target;
                modeWithFreq.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY;
                if (ChangeDisplaySettings(ref modeWithFreq, CDS_TEST) == DISP_CHANGE_SUCCESSFUL &&
                    ChangeDisplaySettings(ref modeWithFreq, 0) == DISP_CHANGE_SUCCESSFUL)
                {
                    return true;
                }
            }

            return false;
        }

        private static List<DEVMODE> EnumerateModes(int flags)
        {
            var list = new List<DEVMODE>();
            DEVMODE mode = CreateDevMode();
            int modeNum = 0;

            while (flags == 0
                ? EnumDisplaySettings(null, modeNum, ref mode)
                : EnumDisplaySettingsEx(null, modeNum, ref mode, flags))
            {
                list.Add(mode);
                mode = CreateDevMode();
                modeNum++;
                if (modeNum > 512) break; // safety guard
            }

            return list;
        }

        private static DEVMODE CreateDevMode()
        {
            return new DEVMODE
            {
                dmSize = (short)Marshal.SizeOf(typeof(DEVMODE))
            };
        }
    }
}
