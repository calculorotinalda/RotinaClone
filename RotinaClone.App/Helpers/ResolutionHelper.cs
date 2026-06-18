using System;
using System.IO;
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
        private const int DISP_CHANGE_SUCCESSFUL = 0;

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        private static extern int ChangeDisplaySettings(ref DEVMODE devMode, int flags);

        public static void SetOptimalResolution()
        {
            try
            {
                // Only try to adjust resolution if running in WinPE (X: drive)
                string systemDir = Environment.SystemDirectory;
                if (string.IsNullOrEmpty(systemDir) || !string.Equals(Path.GetPathRoot(systemDir), @"X:\", StringComparison.OrdinalIgnoreCase))
                {
                    return; // Do not touch resolution on the host system!
                }

                // 1. Get current resolution
                DEVMODE currentMode = new DEVMODE();
                currentMode.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref currentMode))
                {
                    LogHelper.AppendLog("[ResolutionHelper] Falha ao obter resolucao atual.");
                    return;
                }

                LogHelper.AppendLog($"[ResolutionHelper] Resolucao atual: {currentMode.dmPelsWidth}x{currentMode.dmPelsHeight} @ {currentMode.dmDisplayFrequency}Hz ({currentMode.dmBitsPerPel} bits)");

                // 2. Scan for optimal supported resolution
                DEVMODE bestMode = currentMode;
                int bestScore = GetResolutionScore(currentMode.dmPelsWidth, currentMode.dmPelsHeight);

                DEVMODE mode = new DEVMODE();
                mode.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));

                int modeNum = 0;
                while (EnumDisplaySettings(null, modeNum, ref mode))
                {
                    if (mode.dmBitsPerPel == 32)
                    {
                        int score = GetResolutionScore(mode.dmPelsWidth, mode.dmPelsHeight);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestMode = mode;
                        }
                    }
                    modeNum++;
                }

                if (bestScore > GetResolutionScore(currentMode.dmPelsWidth, currentMode.dmPelsHeight))
                {
                    LogHelper.AppendLog($"[ResolutionHelper] Alterando resolucao para a ideal: {bestMode.dmPelsWidth}x{bestMode.dmPelsHeight} @ {bestMode.dmDisplayFrequency}Hz...");
                    
                    bestMode.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL;
                    if (bestMode.dmDisplayFrequency > 0)
                    {
                        bestMode.dmFields |= DM_DISPLAYFREQUENCY;
                    }

                    int result = ChangeDisplaySettings(ref bestMode, 0);
                    if (result == DISP_CHANGE_SUCCESSFUL)
                    {
                        LogHelper.AppendLog($"[ResolutionHelper] Resolucao alterada com sucesso para: {bestMode.dmPelsWidth}x{bestMode.dmPelsHeight}");
                    }
                    else
                    {
                        LogHelper.AppendLog($"[ResolutionHelper] Falha ao alterar resolucao. Codigo de erro: {result}");
                    }
                }
                else
                {
                    LogHelper.AppendLog("[ResolutionHelper] A resolucao atual ja e a ideal ou nenhuma melhor foi encontrada.");
                }
            }
            catch (Exception ex)
            {
                LogHelper.AppendLog($"[ResolutionHelper] Erro ao ajustar resolucao: {ex.Message}");
            }
        }

        private static int GetResolutionScore(int width, int height)
        {
            // Prefer standard high resolutions
            if (width == 1920 && height == 1080) return 1000;
            if (width == 1600 && height == 900) return 800;
            if (width == 1366 && height == 768) return 600;
            if (width == 1280 && height == 720) return 500;
            if (width == 1024 && height == 768) return 300;
            if (width == 800 && height == 600) return 100;

            // Score based on area and aspect ratio (prefer widescreen 16:9)
            double aspectRatio = (double)width / height;
            int score = width * height / 10000;
            
            if (aspectRatio >= 1.7 && aspectRatio <= 1.8)
            {
                score += 200;
            }
            
            return score;
        }
    }
}
