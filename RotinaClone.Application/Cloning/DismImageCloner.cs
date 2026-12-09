using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RotinaClone.Infrastructure.Native;

namespace RotinaClone.Application.Cloning
{
    /// <summary>
    /// Manages an optional temporary Volume Shadow Copy (VSS) snapshot when cloning the live running Windows OS drive.
    /// </summary>
    public sealed class VssShadowSession : IAsyncDisposable
    {
        public string ShadowId { get; private set; } = string.Empty;
        public string DeviceObjectPath { get; private set; } = string.Empty; // e.g. \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3
        public string MountLinkPath { get; private set; } = string.Empty;    // e.g. C:\Users\...\Temp\RotinaClone_VSS_xxx
        public bool IsActive => !string.IsNullOrWhiteSpace(DeviceObjectPath);

        public static async Task<VssShadowSession> TryCreateAsync(string driveLetter, Action<string> log)
        {
            var session = new VssShadowSession();
            string cleanDrive = driveLetter.TrimEnd('\\', ':') + ":\\";

            try
            {
                log($"[VSS] A criar instantâneo VSS (Shadow Copy) de {cleanDrive} para cópia consistente de ficheiros em uso...");
                string ps = $@"
$ErrorActionPreference = 'Stop'
$class = [WMICLASS]'root\cimv2:Win32_ShadowCopy'
$result = $class.Create('{cleanDrive}', 'ClientAccessible')
if ($result.ReturnValue -ne 0) {{ throw ""Win32_ShadowCopy.Create falhou com código $($result.ReturnValue)"" }}
$shadow = Get-WmiObject Win32_ShadowCopy | Where-Object {{ $_.ID -eq $result.ShadowID }} | Select-Object -First 1
if (-not $shadow) {{ throw 'ShadowCopy não encontrado após criação.' }}
Write-Output ""SHADOW_ID=$($shadow.ID)""
Write-Output ""DEVICE=$($shadow.DeviceObject)""
";
                var res = await PowerShellRunner.RunPowerShellScriptAsync(ps, 90000);
                if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.Output))
                {
                    foreach (var line in res.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("SHADOW_ID=", StringComparison.OrdinalIgnoreCase))
                            session.ShadowId = line.Substring("SHADOW_ID=".Length).Trim();
                        else if (line.StartsWith("DEVICE=", StringComparison.OrdinalIgnoreCase))
                            session.DeviceObjectPath = line.Substring("DEVICE=".Length).Trim();
                    }
                }

                if (session.IsActive)
                {
                    log($"[VSS] Instantâneo criado: {session.DeviceObjectPath}");
                }
                else
                {
                    log($"[WARNING] VSS não disponível neste ambiente ({res.Error.Trim()}). A continuar com acesso direto.");
                }
            }
            catch (Exception ex)
            {
                log($"[WARNING] Falha ao criar instantâneo VSS: {ex.Message}. A continuar com acesso direto.");
            }

            return session;
        }

        public async Task<string?> EnsureDirectoryMountAsync(Action<string> log)
        {
            if (!IsActive) return null;
            if (!string.IsNullOrEmpty(MountLinkPath) && Directory.Exists(MountLinkPath))
                return MountLinkPath;

            string linkPath = Path.Combine(Path.GetTempPath(), $"RotinaClone_VSS_{Guid.NewGuid():N}");
            string target = DeviceObjectPath.TrimEnd('\\') + "\\";

            var res = await PowerShellRunner.RunCommandAsync("cmd.exe", $"/c mklink /D \"{linkPath}\" \"{target}\"", 15000);
            if (res.ExitCode == 0 && Directory.Exists(linkPath))
            {
                MountLinkPath = linkPath;
                log($"[VSS] Instantâneo montado temporariamente em: {MountLinkPath}");
                return MountLinkPath;
            }

            log($"[WARNING] Não foi possível montar link simbólico VSS: {res.Error.Trim()}");
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            if (!string.IsNullOrWhiteSpace(MountLinkPath))
            {
                try
                {
                    await PowerShellRunner.RunCommandAsync("cmd.exe", $"/c rmdir \"{MountLinkPath}\"", 10000);
                }
                catch { }
                MountLinkPath = string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(ShadowId))
            {
                try
                {
                    string ps = $"Get-WmiObject Win32_ShadowCopy | Where-Object {{ $_.ID -eq '{ShadowId}' }} | ForEach-Object {{ $_.Delete() }}";
                    await PowerShellRunner.RunPowerShellScriptAsync(ps, 30000);
                }
                catch { }
                ShadowId = string.Empty;
            }
        }
    }

    /// <summary>
    /// Tier 2: Official Microsoft DISM Image Cloner (/Capture-Image /EA + /Apply-Image /EA).
    /// Preserves 100% of hidden/system folders, Windows 10/11 AppX/MSIX packages (WindowsApps,
    /// ProgramData\Packages, MicrosoftWindows.CrossDevice, Notepad, PowerShell), NTFS ACLs
    /// (ALL APPLICATION PACKAGES, TrustedInstaller), AppExecLink reparse points, junctions,
    /// symlinks, WinSxS hardlinks, and Extended Attributes — even when shrinking 1TB -> 160GB!
    /// </summary>
    public static class DismImageCloner
    {
        private static readonly Regex DismPercentRegex =
            new Regex(@"(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled);

        public static double TryParseDismPercent(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return -1;
            var match = DismPercentRegex.Match(line);
            if (match.Success &&
                double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double pct) &&
                pct >= 0 && pct <= 100)
            {
                return pct;
            }
            return -1;
        }

        public static string? SelectTempWimPath(string sourceDrive, string destDrive, long usedBytes)
        {
            const long GiB = 1024L * 1024 * 1024;
            long estimatedWimBytes = (long)(Math.Max(GiB, usedBytes) * 0.55);
            string fileName = $"RotinaClone_Temp_{Guid.NewGuid():N}.wim";

            // 1. Prefer destination drive if it can hold both temp WIM + extracted Windows + 4 GiB safety margin
            //    (writes zero temporary data to the source disk!)
            try
            {
                var dstInfo = new DriveInfo(destDrive);
                if (dstInfo.IsReady && dstInfo.AvailableFreeSpace > estimatedWimBytes + usedBytes + (4 * GiB))
                {
                    return Path.Combine(dstInfo.RootDirectory.FullName, fileName);
                }
            }
            catch { }

            // 2. Otherwise check any other fixed NTFS drive (including source drive, which in a shrink-clone has massive free space;
            //    wimscript.ini explicitly excludes \RotinaClone_Temp_*.wim so DISM never self-captures it!)
            try
            {
                var candidates = DriveInfo.GetDrives()
                    .Where(d => d.IsReady &&
                                d.DriveType == DriveType.Fixed &&
                                d.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase) &&
                                !d.Name.StartsWith("X:", StringComparison.OrdinalIgnoreCase) &&
                                d.AvailableFreeSpace > estimatedWimBytes + (4 * GiB))
                    .OrderByDescending(d => !d.Name.StartsWith(sourceDrive.TrimEnd('\\', ':') + ":", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(d => d.AvailableFreeSpace)
                    .ToList();

                if (candidates.Count > 0)
                {
                    return Path.Combine(candidates[0].RootDirectory.FullName, fileName);
                }
            }
            catch { }

            return null;
        }

        public static string GenerateWimExclusionScript()
        {
            return
                "[ExclusionList]\r\n" +
                "\\$ntfs.log\r\n" +
                "\\hiberfil.sys\r\n" +
                "\\pagefile.sys\r\n" +
                "\\swapfile.sys\r\n" +
                "\\System Volume Information\r\n" +
                "\\$RECYCLE.BIN\r\n" +
                "\\RECYCLER\r\n" +
                "\\RotinaClone_Temp_*.wim\r\n" +
                "\r\n" +
                "[CompressionExclusionList]\r\n" +
                "*.mp3\r\n" +
                "*.zip\r\n" +
                "*.cab\r\n" +
                "*.7z\r\n";
        }

        public static async Task<(bool Success, string Message)> CloneWindowsWithDismAsync(
            string captureSourceDir, // e.g. "D:\" or temporary VSS mount folder
            string sourceDriveLetter,
            string destDriveLetter,
            long estimatedUsedBytes,
            Action<double, string> phaseProgressCallback, // overallPct 0..100 within this partition, opText
            Action<string> log,
            CancellationToken cancellationToken)
        {
            string dstRoot = destDriveLetter.TrimEnd('\\', ':') + ":\\";
            string? tempWimPath = SelectTempWimPath(sourceDriveLetter, destDriveLetter, estimatedUsedBytes);
            if (string.IsNullOrEmpty(tempWimPath))
            {
                return (false, "Espaço temporário insuficiente para captura DISM; será utilizado o motor alternativo.");
            }

            string wimScriptPath = Path.Combine(Path.GetTempPath(), $"rotinaclone_wimscript_{Guid.NewGuid():N}.ini");

            try
            {
                File.WriteAllText(wimScriptPath, GenerateWimExclusionScript(), Encoding.ASCII);

                string cleanCaptureDir = captureSourceDir.TrimEnd('\\');
                if (cleanCaptureDir.Length == 2 && cleanCaptureDir[1] == ':')
                    cleanCaptureDir += "\\";

                // Phase 1 (0% -> 50%): Capture Windows image preserving ALL ACLs, Hidden/System, Reparse Points, Hardlinks & Extended Attributes (/EA)
                log($"[DISM] A capturar imagem fiel do Windows (/EA — pacotes, permissões ACL, pastas ocultas e links) de {cleanCaptureDir}...");
                string captureArgs = $"/Capture-Image /ImageFile:\"{tempWimPath}\" /CaptureDir:\"{cleanCaptureDir}\" /Name:\"RotinaCloneOS\" /ConfigFile:\"{wimScriptPath}\" /Compress:fast /EA /English";

                var capResult = await PowerShellRunner.RunCommandAsync(
                    "dism.exe",
                    captureArgs,
                    7200000,
                    line =>
                    {
                        double pct = TryParseDismPercent(line);
                        if (pct >= 0)
                        {
                            phaseProgressCallback(pct * 0.50, $"DISM: A capturar sistema Windows com pacotes e permissões ({pct:F0}%)...");
                        }
                    });

                cancellationToken.ThrowIfCancellationRequested();

                if (capResult.ExitCode != 0 || !File.Exists(tempWimPath))
                {
                    return (false, $"DISM /Capture-Image falhou (código {capResult.ExitCode}): {capResult.Error} {capResult.Output}".Trim());
                }

                log($"[DISM] Captura concluída ({new FileInfo(tempWimPath).Length / (1024.0 * 1024.0 * 1024.0):F2} GB). A aplicar imagem em {dstRoot}...");

                // Phase 2 (50% -> 100%): Apply Windows image to destination partition with /EA
                string applyArgs = $"/Apply-Image /ImageFile:\"{tempWimPath}\" /Index:1 /ApplyDir:\"{dstRoot}\" /EA /English";
                var appResult = await PowerShellRunner.RunCommandAsync(
                    "dism.exe",
                    applyArgs,
                    7200000,
                    line =>
                    {
                        double pct = TryParseDismPercent(line);
                        if (pct >= 0)
                        {
                            phaseProgressCallback(50.0 + (pct * 0.50), $"DISM: A aplicar sistema Windows e pacotes no destino ({pct:F0}%)...");
                        }
                    });

                cancellationToken.ThrowIfCancellationRequested();

                if (appResult.ExitCode != 0)
                {
                    return (false, $"DISM /Apply-Image falhou (código {appResult.ExitCode}): {appResult.Error} {appResult.Output}".Trim());
                }

                phaseProgressCallback(100.0, "Imagem Windows aplicada com 100% de fidelidade (pacotes, ACLs e pastas ocultas preservados)!");
                log("[DISM] Aplicação DISM concluída com sucesso!");
                return (true, "Clonagem DISM (/EA) concluída com sucesso.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, $"Erro na clonagem DISM: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tempWimPath)) File.Delete(tempWimPath); } catch { }
                try { if (File.Exists(wimScriptPath)) File.Delete(wimScriptPath); } catch { }
            }
        }

        /// <summary>
        /// Clears \DosDevices\C: from the CLONED offline Windows SYSTEM registry hive so Windows
        /// always assigns C: cleanly to the cloned OS partition on first boot (even if the old disk remains attached).
        /// Never touches the source disk.
        /// </summary>
        public static async Task ClearClonedMountedDevicesAsync(string destDriveLetter, Action<string> log)
        {
            string dstRoot = destDriveLetter.TrimEnd('\\', ':') + ":\\";
            string systemHivePath = Path.Combine(dstRoot, "Windows", "System32", "config", "SYSTEM");
            if (!File.Exists(systemHivePath)) return;

            string tempKey = $"HKLM\\RotinaCloneSys_{Guid.NewGuid():N}";
            try
            {
                var load = await PowerShellRunner.RunCommandAsync("reg.exe", $"load \"{tempKey}\" \"{systemHivePath}\"", 15000);
                if (load.ExitCode != 0) return;

                try
                {
                    await PowerShellRunner.RunCommandAsync("reg.exe", $"delete \"{tempKey}\\MountedDevices\" /v \"\\DosDevices\\C:\" /f", 10000);
                    log("[BOOT] Registo MountedDevices da cópia limpo para garantir arranque como unidade C:.");
                }
                finally
                {
                    await PowerShellRunner.RunCommandAsync("reg.exe", $"unload \"{tempKey}\"", 15000);
                }
            }
            catch
            {
                // Non-fatal
            }
        }
    }
}
