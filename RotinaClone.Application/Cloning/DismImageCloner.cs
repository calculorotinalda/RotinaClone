using System;
using System.Diagnostics;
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
    /// Manages a temporary Volume Shadow Copy (VSS) snapshot when cloning the live running Windows OS drive.
    /// Mounts the shadow copy as a real root drive letter (e.g. V:\) via DefineDosDevice so DISM & Robocopy
    /// treat it as a true NTFS root volume with zero symlink hangs or Temp-folder permission issues.
    /// </summary>
    public sealed class VssShadowSession : IAsyncDisposable
    {
        public string ShadowId { get; private set; } = string.Empty;
        public string DeviceObjectPath { get; private set; } = string.Empty; // e.g. \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy23
        public string DosDeviceLetter { get; private set; } = string.Empty;  // e.g. "V:"
        public string NtDevicePath { get; private set; } = string.Empty;     // e.g. \Device\HarddiskVolumeShadowCopy23
        public string MountLinkPath { get; private set; } = string.Empty;    // Fallback symlink path if DefineDosDevice fails
        public bool IsActive => !string.IsNullOrWhiteSpace(DeviceObjectPath);

        public static async Task<VssShadowSession> TryCreateAsync(
            string driveLetter,
            Action<string> log,
            CancellationToken cancellationToken = default)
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
                var res = await PowerShellRunner.RunPowerShellScriptAsync(ps, 90000, null, cancellationToken);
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
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log($"[WARNING] Falha ao criar instantâneo VSS: {ex.Message}. A continuar com acesso direto.");
            }

            return session;
        }

        public static string ExtractNtDevicePath(string deviceObjectPath)
        {
            if (string.IsNullOrWhiteSpace(deviceObjectPath))
                return string.Empty;

            string trimmed = deviceObjectPath.Trim().TrimEnd('\\');
            const string globalRootPrefix = @"\\?\GLOBALROOT";
            if (trimmed.StartsWith(globalRootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Substring(globalRootPrefix.Length);
            }
            return trimmed;
        }

        /// <summary>
        /// Mounts the VSS snapshot as a real temporary root drive letter (e.g. V:\) via DefineDosDevice,
        /// falling back to a directory symbolic link with trailing backslash if needed.
        /// </summary>
        public async Task<string?> EnsureDirectoryMountAsync(Action<string> log, CancellationToken cancellationToken = default)
        {
            if (!IsActive) return null;

            if (!string.IsNullOrEmpty(DosDeviceLetter) && Directory.Exists(DosDeviceLetter + "\\"))
                return DosDeviceLetter + "\\";

            if (!string.IsNullOrEmpty(MountLinkPath) && Directory.Exists(MountLinkPath))
                return MountLinkPath.TrimEnd('\\') + "\\";

            // Primary: Map VSS device directly to a real unused root drive letter via Win32 DefineDosDevice
            string ntPath = ExtractNtDevicePath(DeviceObjectPath);
            if (!string.IsNullOrEmpty(ntPath) && ntPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            {
                var freeLetters = DiskBootAndResizeHelper.AllocateFreeDriveLetters(1);
                if (freeLetters.Count > 0)
                {
                    string dosLetter = freeLetters[0].TrimEnd(':') + ":";
                    if (DiskWin32.DefineDosDevice(DiskWin32.DDD_RAW_TARGET_PATH, dosLetter, ntPath))
                    {
                        await Task.Delay(250, cancellationToken);
                        if (Directory.Exists(dosLetter + "\\"))
                        {
                            DosDeviceLetter = dosLetter;
                            NtDevicePath = ntPath;
                            log($"[VSS] Instantâneo montado como unidade raiz temporária: {dosLetter}\\");
                            return dosLetter + "\\";
                        }

                        // Undo mapping if directory didn't become accessible
                        DiskWin32.DefineDosDevice(
                            DiskWin32.DDD_RAW_TARGET_PATH | DiskWin32.DDD_REMOVE_DEFINITION | DiskWin32.DDD_EXACT_MATCH_ON_REMOVE,
                            dosLetter,
                            ntPath);
                    }
                }
            }

            // Fallback: Directory symbolic link (always returned WITH trailing backslash so DISM traverses into volume root!)
            string linkPath = Path.Combine(Path.GetTempPath(), $"RotinaClone_VSS_{Guid.NewGuid():N}");
            string target = DeviceObjectPath.TrimEnd('\\') + "\\";

            var res = await PowerShellRunner.RunCommandAsync("cmd.exe", $"/c mklink /D \"{linkPath}\" \"{target}\"", 15000, null, cancellationToken);
            if (res.ExitCode == 0 && Directory.Exists(linkPath))
            {
                MountLinkPath = linkPath;
                log($"[VSS] Instantâneo montado via link simbólico temporário: {MountLinkPath}\\");
                return MountLinkPath + "\\";
            }

            log($"[WARNING] Não foi possível montar o instantâneo VSS: {res.Error.Trim()}");
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            if (!string.IsNullOrWhiteSpace(DosDeviceLetter) && !string.IsNullOrWhiteSpace(NtDevicePath))
            {
                try
                {
                    DiskWin32.DefineDosDevice(
                        DiskWin32.DDD_RAW_TARGET_PATH | DiskWin32.DDD_REMOVE_DEFINITION | DiskWin32.DDD_EXACT_MATCH_ON_REMOVE,
                        DosDeviceLetter,
                        NtDevicePath);
                }
                catch { }
                DosDeviceLetter = string.Empty;
                NtDevicePath = string.Empty;
            }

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
            // Conservative compressed WIM size estimate (~72% upper bound) + 4 GiB safety margin
            long estimatedWimBytes = (long)(Math.Max(GiB, usedBytes) * 0.72);
            string fileName = $"RotinaClone_Temp_{Guid.NewGuid():N}.wim";

            // 1. Prefer destination drive if it can hold BOTH temp WIM + extracted Windows + 4 GiB safety margin
            try
            {
                var dstInfo = new DriveInfo(destDrive);
                if (dstInfo.IsReady && dstInfo.AvailableFreeSpace > estimatedWimBytes + usedBytes + (4 * GiB))
                {
                    return Path.Combine(dstInfo.RootDirectory.FullName, fileName);
                }
            }
            catch { }

            // 2. Otherwise pick the fixed NTFS drive with the MOST free space (skipping WinPE X:\)
            try
            {
                var candidates = DriveInfo.GetDrives()
                    .Where(d => d.IsReady &&
                                d.DriveType == DriveType.Fixed &&
                                d.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase) &&
                                !d.Name.StartsWith("X:", StringComparison.OrdinalIgnoreCase) &&
                                d.AvailableFreeSpace > estimatedWimBytes + (4 * GiB))
                    .OrderByDescending(d => d.AvailableFreeSpace)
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
                "*.mp4\r\n" +
                "*.mkv\r\n" +
                "*.zip\r\n" +
                "*.cab\r\n" +
                "*.7z\r\n";
        }

        public static async Task<(bool Success, string Message)> CloneWindowsWithDismAsync(
            string captureSourceDir, // e.g. "V:\" (mounted VSS root drive) or "D:\" (offline Windows)
            string sourceDriveLetter,
            string destDriveLetter,
            long estimatedUsedBytes,
            Action<double, long, long, string> phaseProgressCallback, // overallPct (0..100), effectiveBytesDone, effectiveTotalBytes, opText
            Action<string> log,
            CancellationToken cancellationToken)
        {
            string dstRoot = destDriveLetter.TrimEnd('\\', ':') + ":\\";
            string? tempWimPath = SelectTempWimPath(sourceDriveLetter, destDriveLetter, estimatedUsedBytes);
            if (string.IsNullOrEmpty(tempWimPath))
            {
                return (false, "Espaço temporário insuficiente para captura DISM; será utilizado o motor alternativo.");
            }

            long estimatedWimFinalBytes = Math.Max(512L * 1024 * 1024, (long)(estimatedUsedBytes * 0.50));
            long initialDestUsedBytes = 0;
            try
            {
                var dstInfo = new DriveInfo(dstRoot);
                if (dstInfo.IsReady)
                    initialDestUsedBytes = Math.Max(0, dstInfo.TotalSize - dstInfo.AvailableFreeSpace);
            }
            catch { }

            string wimRoot = Path.GetPathRoot(tempWimPath) ?? string.Empty;
            string freeInfo = string.Empty;
            try
            {
                if (!string.IsNullOrEmpty(wimRoot))
                {
                    var wimDrive = new DriveInfo(wimRoot);
                    if (wimDrive.IsReady)
                        freeInfo = $" ({wimDrive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0):F1} GB livres)";
                }
            }
            catch { }

            string wimScriptPath = Path.Combine(Path.GetTempPath(), $"rotinaclone_wimscript_{Guid.NewGuid():N}.ini");

            try
            {
                File.WriteAllText(wimScriptPath, GenerateWimExclusionScript(), Encoding.ASCII);

                // Always keep trailing backslash so DISM captures the volume contents, never a symlink stub!
                string normalizedCaptureDir = captureSourceDir.TrimEnd('\\') + "\\";

                log($"[DISM] Ficheiro temporário WIM: {tempWimPath}{freeInfo}");
                log($"[DISM] Fase 1/2 — A capturar imagem fiel do Windows (/EA — pacotes, permissões ACL, pastas ocultas e links) de {normalizedCaptureDir}...");

                bool useEa = true;
                var capResult = await RunDismCaptureWithMonitorAsync(
                    tempWimPath,
                    normalizedCaptureDir,
                    wimScriptPath,
                    useEa,
                    estimatedUsedBytes,
                    estimatedWimFinalBytes,
                    phaseProgressCallback,
                    log,
                    cancellationToken);

                // Fallback for older Windows 10/WinPE builds that don't recognize /EA (Error 87)
                if (capResult.ExitCode == 87 &&
                    (capResult.Output.Contains("ea", StringComparison.OrdinalIgnoreCase) ||
                     capResult.Error.Contains("ea", StringComparison.OrdinalIgnoreCase)))
                {
                    log("[WARNING] Esta versão do DISM não suporta /EA (Error 87). A repetir captura DISM padrão...");
                    try { if (File.Exists(tempWimPath)) File.Delete(tempWimPath); } catch { }
                    useEa = false;
                    capResult = await RunDismCaptureWithMonitorAsync(
                        tempWimPath,
                        normalizedCaptureDir,
                        wimScriptPath,
                        useEa,
                        estimatedUsedBytes,
                        estimatedWimFinalBytes,
                        phaseProgressCallback,
                        log,
                        cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (capResult.ExitCode != 0 || !File.Exists(tempWimPath))
                {
                    string detail = !string.IsNullOrWhiteSpace(capResult.Error) ? capResult.Error.Trim() : capResult.Output.Trim();
                    if (detail.Length > 400) detail = detail.Substring(detail.Length - 400);
                    return (false, $"DISM /Capture-Image falhou (código {capResult.ExitCode}): {detail}");
                }

                long capturedWimSize = new FileInfo(tempWimPath).Length;
                log($"[DISM] Fase 1/2 concluída ({capturedWimSize / (1024.0 * 1024.0 * 1024.0):F2} GB capturados). Fase 2/2 — A aplicar imagem fiel em {dstRoot}...");

                var appResult = await RunDismApplyWithMonitorAsync(
                    tempWimPath,
                    dstRoot,
                    useEa,
                    estimatedUsedBytes,
                    initialDestUsedBytes,
                    phaseProgressCallback,
                    log,
                    cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                if (appResult.ExitCode != 0)
                {
                    string detail = !string.IsNullOrWhiteSpace(appResult.Error) ? appResult.Error.Trim() : appResult.Output.Trim();
                    if (detail.Length > 400) detail = detail.Substring(detail.Length - 400);
                    return (false, $"DISM /Apply-Image falhou (código {appResult.ExitCode}): {detail}");
                }

                phaseProgressCallback(100.0, estimatedUsedBytes, estimatedUsedBytes, "Imagem Windows aplicada com 100% de fidelidade (pacotes, ACLs e pastas ocultas preservados)!");
                log("[DISM] Fase 2/2 concluída com sucesso!");
                return (true, "Clonagem DISM concluída com sucesso.");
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

        public static string FormatDismDirArg(string dir)
        {
            string normalized = dir.Trim().TrimEnd('\\') + "\\";
            // Standard root drive like "V:\" or "Y:\" -> pass unquoted matching Microsoft's official DISM syntax
            // (avoids trailing \" escaping the closing quote in Windows CRT argument parsing!)
            if (normalized.Length == 3 && char.IsLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\')
            {
                return normalized;
            }
            // Subdirectory path -> double the trailing backslash inside quotes so CRT unescapes \\" cleanly to \" -> \ + end-quote
            return $"\"{normalized}\\\"";
        }

        private static async Task<(int ExitCode, string Output, string Error)> RunDismCaptureWithMonitorAsync(
            string tempWimPath,
            string captureDir,
            string wimScriptPath,
            bool useEa,
            long estimatedUsedBytes,
            long estimatedWimFinalBytes,
            Action<double, long, long, string> phaseProgressCallback,
            Action<string> log,
            CancellationToken cancellationToken)
        {
            string eaArg = useEa ? " /EA" : string.Empty;
            string captureDirArg = FormatDismDirArg(captureDir);
            string captureArgs = $"/Capture-Image /ImageFile:\"{tempWimPath}\" /CaptureDir:{captureDirArg} /Name:\"RotinaCloneOS\" /ConfigFile:\"{wimScriptPath}\" /Compress:fast{eaArg} /English";

            double latestDismPct = 0;
            var phaseWatch = Stopwatch.StartNew();

            using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var monitorTask = Task.Run(async () =>
            {
                while (!monitorCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        long wimBytes = 0;
                        try
                        {
                            var fi = new FileInfo(tempWimPath);
                            if (fi.Exists) wimBytes = fi.Length;
                        }
                        catch { }

                        double pctFromFile = wimBytes > 0
                            ? Math.Min(98.0, (double)wimBytes / Math.Max(1, estimatedWimFinalBytes) * 100.0)
                            : 0;
                        double effectivePhasePct = Math.Max(Volatile.Read(ref latestDismPct), pctFromFile);
                        double overallPct = Math.Min(49.0, effectivePhasePct * 0.49);

                        // Map capture progress onto half of total work so speed & ETA stay continuous across capture+apply
                        long approxWorkBytes = wimBytes > 0
                            ? Math.Min(estimatedUsedBytes / 2, (long)(estimatedUsedBytes * 0.5 * (effectivePhasePct / 100.0)))
                            : 0;

                        string opText = (wimBytes == 0 && effectivePhasePct < 1.0)
                            ? $"DISM (Fase 1/2): A indexar ficheiros e pacotes do Windows ({phaseWatch.Elapsed:mm\\:ss})..."
                            : $"DISM (Fase 1/2): A capturar imagem Windows ({effectivePhasePct:F0}% • {wimBytes / (1024.0 * 1024.0 * 1024.0):F2} GB)...";

                        phaseProgressCallback(overallPct, approxWorkBytes, estimatedUsedBytes, opText);
                    }
                    catch { }

                    try { await Task.Delay(1000, monitorCts.Token); } catch { break; }
                }
            }, monitorCts.Token);

            try
            {
                return await PowerShellRunner.RunCommandAsync(
                    "dism.exe",
                    captureArgs,
                    7200000,
                    line =>
                    {
                        double pct = TryParseDismPercent(line);
                        if (pct >= 0)
                        {
                            Volatile.Write(ref latestDismPct, pct);
                        }
                        else if (IsInterestingDismLogLine(line))
                        {
                            log($"[DISM] {line.Trim()}");
                        }
                    },
                    cancellationToken);
            }
            finally
            {
                monitorCts.Cancel();
                try { await monitorTask; } catch { }
            }
        }

        private static async Task<(int ExitCode, string Output, string Error)> RunDismApplyWithMonitorAsync(
            string tempWimPath,
            string dstRoot,
            bool useEa,
            long estimatedUsedBytes,
            long initialDestUsedBytes,
            Action<double, long, long, string> phaseProgressCallback,
            Action<string> log,
            CancellationToken cancellationToken)
        {
            string eaArg = useEa ? " /EA" : string.Empty;
            string applyDirArg = FormatDismDirArg(dstRoot);
            string applyArgs = $"/Apply-Image /ImageFile:\"{tempWimPath}\" /Index:1 /ApplyDir:{applyDirArg}{eaArg} /English";

            double latestDismPct = 0;

            using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var monitorTask = Task.Run(async () =>
            {
                while (!monitorCts.Token.IsCancellationRequested)
                {
                    try
                    {
                        long writtenBytes = 0;
                        try
                        {
                            var dstInfo = new DriveInfo(dstRoot);
                            if (dstInfo.IsReady)
                            {
                                long currUsed = Math.Max(0, dstInfo.TotalSize - dstInfo.AvailableFreeSpace);
                                writtenBytes = Math.Max(0, currUsed - initialDestUsedBytes);
                            }
                        }
                        catch { }

                        double pctFromDisk = writtenBytes > 0
                            ? Math.Min(98.0, (double)writtenBytes / Math.Max(1, estimatedUsedBytes) * 100.0)
                            : 0;
                        double effectivePhasePct = Math.Max(Volatile.Read(ref latestDismPct), pctFromDisk);
                        double overallPct = Math.Min(98.0, 50.0 + (effectivePhasePct * 0.48));

                        long workBytes = Math.Min(estimatedUsedBytes, (estimatedUsedBytes / 2) + (writtenBytes / 2));
                        string opText = $"DISM (Fase 2/2): A aplicar Windows e pacotes no destino ({effectivePhasePct:F0}% • {writtenBytes / (1024.0 * 1024.0 * 1024.0):F1} GB)...";

                        phaseProgressCallback(overallPct, workBytes, estimatedUsedBytes, opText);
                    }
                    catch { }

                    try { await Task.Delay(1000, monitorCts.Token); } catch { break; }
                }
            }, monitorCts.Token);

            try
            {
                return await PowerShellRunner.RunCommandAsync(
                    "dism.exe",
                    applyArgs,
                    7200000,
                    line =>
                    {
                        double pct = TryParseDismPercent(line);
                        if (pct >= 0)
                        {
                            Volatile.Write(ref latestDismPct, pct);
                        }
                        else if (IsInterestingDismLogLine(line))
                        {
                            log($"[DISM] {line.Trim()}");
                        }
                    },
                    cancellationToken);
            }
            finally
            {
                monitorCts.Cancel();
                try { await monitorTask; } catch { }
            }
        }

        private static bool IsInterestingDismLogLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;
            string t = line.Trim();
            if (t.StartsWith("[") && t.EndsWith("]")) return false; // progress bar frame
            if (t.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("Saving image", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("Applying image", StringComparison.OrdinalIgnoreCase) ||
                t.StartsWith("The operation completed", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("[STDERR]", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// Clears the MountedDevices key from the CLONED offline Windows SYSTEM registry hive so Windows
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
                    await PowerShellRunner.RunCommandAsync("reg.exe", $"delete \"{tempKey}\\MountedDevices\" /f", 10000);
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
