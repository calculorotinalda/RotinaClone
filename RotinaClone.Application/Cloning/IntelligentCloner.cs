using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using RotinaClone.Domain.Models;
using RotinaClone.Infrastructure.Native;

namespace RotinaClone.Application.Cloning
{
    public class IntelligentCloner
    {
        private const int ClusterSize = 4096; // Standard NTFS cluster size

        public async Task ExecuteAsync(
            CloneOptions options,
            Action<CloneSession> progressCallback,
            CancellationToken cancellationToken)
        {
            var session = new CloneSession
            {
                Status = "Running",
                CurrentOperation = "A inicializar motor de clonagem inteligente..."
            };
            progressCallback(session);

            if (options.IsSimulation)
            {
                await Task.Run(() => RunIntelligentSimulation(options, progressCallback, cancellationToken, session), cancellationToken);
                return;
            }

            bool success = await PerformRealCloneAsync(options, progressCallback, session, cancellationToken);
            if (!success && session.Status != "Cancelled")
            {
                session.Status = "Failed";
                if (string.IsNullOrWhiteSpace(session.CurrentOperation) || session.CurrentOperation.StartsWith("A "))
                {
                    session.CurrentOperation = "A clonagem falhou. Verifique os registos para mais detalhes.";
                }
                progressCallback(session);
            }
        }

        private void EmitLog(CloneSession session, Action<CloneSession> progressCallback, string message)
        {
            session.LogMessage = message;
            progressCallback(session);
            session.LogMessage = string.Empty;
        }

        private async Task<bool> PerformRealCloneAsync(
            CloneOptions options,
            Action<CloneSession> progressCallback,
            CloneSession session,
            CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                BootMode detectedBoot = BootEnvironmentHelper.GetCurrentBootMode();
                BootMode resolvedBoot = BootEnvironmentHelper.ResolveBootMode(options.TargetBootMode);

                session.CurrentOperation = "A analisar arranque do Windows e partições de origem...";
                EmitLog(session, progressCallback, $"Arranque detetado do Windows: {BootEnvironmentHelper.GetBootModeDisplayName(detectedBoot)}");
                EmitLog(session, progressCallback, $"Modo de arranque selecionado para o clone: {BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)}");
                EmitLog(session, progressCallback, $"Auto-ajuste de tamanho do disco: {(options.ResizePartitions ? "ATIVADO" : "DESATIVADO")}");

                var sourcePartitions = QuerySourcePartitions(options.SourceDiskIndex);
                if (sourcePartitions.Count == 0)
                {
                    EmitLog(session, progressCallback, "[ERROR] Nenhuma partição legível encontrada no disco de origem.");
                    return false;
                }

                long sourceDiskBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.SourceDiskIndex);
                long destDiskBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.DestinationDiskIndex);
                if (destDiskBytes <= 0)
                {
                    EmitLog(session, progressCallback, $"[ERROR] Não foi possível determinar a capacidade do Disco {options.DestinationDiskIndex}.");
                    return false;
                }

                bool isWindowsDisk = sourcePartitions.Any(p => p.IsWindowsOs);
                EmitLog(session, progressCallback, $"Disco de origem: {sourceDiskBytes / (1024.0 * 1024.0 * 1024.0):F1} GB | Disco de destino: {destDiskBytes / (1024.0 * 1024.0 * 1024.0):F1} GB");
                EmitLog(session, progressCallback, isWindowsDisk
                    ? $"Sistema operativo Windows detetado na origem. Será criada estrutura de arranque {resolvedBoot} ({(resolvedBoot == BootMode.Uefi ? "GPT + EFI + MSR" : "MBR + System Reserved Ativa")})."
                    : $"Disco de dados detetado (sem pasta Windows). Tabela de partições destino: {(resolvedBoot == BootMode.Uefi ? "GPT" : "MBR")}.");

                // Calculate target partition layout (auto-resize or keep original sizes)
                var plan = PartitionLayoutPlanner.BuildPlan(
                    sourcePartitions,
                    destDiskBytes,
                    resolvedBoot,
                    options.ResizePartitions,
                    isWindowsDisk);

                if (!plan.IsValid)
                {
                    EmitLog(session, progressCallback, $"[ERROR] {plan.ValidationError}");
                    session.CurrentOperation = plan.ValidationError;
                    return false;
                }

                // Allocate free temporary drive letters so there are no collisions
                int lettersNeeded = plan.DataPartitions.Count + (plan.IsWindowsDisk ? 1 : 0);
                var freeLetters = DiskBootAndResizeHelper.AllocateFreeDriveLetters(lettersNeeded);
                if (freeLetters.Count < lettersNeeded)
                {
                    EmitLog(session, progressCallback, "[ERROR] Não existem letras de unidade livres suficientes no Windows para montar as partições de destino.");
                    return false;
                }

                int letterIdx = 0;
                if (plan.IsWindowsDisk)
                {
                    plan.BootPartitionTempLetter = freeLetters[letterIdx++];
                }
                foreach (var targetPart in plan.DataPartitions)
                {
                    targetPart.AssignedTempLetter = freeLetters[letterIdx++];
                    string resizeTag = targetPart.UseRemainingSpace && options.ResizePartitions
                        ? "auto-ajustada para o espaço total disponível"
                        : $"{targetPart.TargetSizeBytes / (1024.0 * 1024.0 * 1024.0):F1} GB";
                    EmitLog(session, progressCallback,
                        $"Plano: {targetPart.Source.DriveLetter} ({targetPart.Source.OriginalSizeBytes / (1024.0 * 1024.0 * 1024.0):F1} GB) -> {targetPart.AssignedTempLetter}: ({targetPart.TargetSizeBytes / (1024.0 * 1024.0 * 1024.0):F1} GB, {resizeTag})");
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Step 1: Partition & format destination disk with diskpart
                session.CurrentOperation = $"A particionar Disco {options.DestinationDiskIndex} em modo {plan.PartitionStyle} ({resolvedBoot})...";
                progressCallback(session);

                string diskpartScript = PartitionLayoutPlanner.GenerateDiskpartScript(options.DestinationDiskIndex, plan, options.Align4K);
                string tempScriptFile = Path.Combine(Path.GetTempPath(), $"rotinaclone_diskpart_{Guid.NewGuid():N}.txt");
                File.WriteAllText(tempScriptFile, diskpartScript);

                var dpResult = await PowerShellRunner.RunCommandAsync("diskpart.exe", $"/s \"{tempScriptFile}\"", 120000);
                try { File.Delete(tempScriptFile); } catch { }

                if (dpResult.ExitCode != 0)
                {
                    EmitLog(session, progressCallback, $"[ERROR] Falha no diskpart (código {dpResult.ExitCode}): {dpResult.Error} {dpResult.Output}");
                    return false;
                }

                EmitLog(session, progressCallback, $"Disco {options.DestinationDiskIndex} particionado em {plan.PartitionStyle} e formatado com sucesso.");

                // Wait briefly for Windows to mount all newly assigned letters
                session.CurrentOperation = "A aguardar montagem das partições de destino...";
                progressCallback(session);
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    if (plan.DataPartitions.All(p => Directory.Exists(p.AssignedTempLetter + ":\\")))
                        break;
                    await Task.Delay(1000, cancellationToken);
                }

                foreach (var targetPart in plan.DataPartitions)
                {
                    if (!Directory.Exists(targetPart.AssignedTempLetter + ":\\"))
                    {
                        EmitLog(session, progressCallback, $"[ERROR] A unidade de destino {targetPart.AssignedTempLetter}: não ficou acessível após a formatação.");
                        return false;
                    }
                }

                // Step 2: Copy files for each partition using Robocopy
                long totalUsedBytes = Math.Max(1, plan.DataPartitions.Sum(p => Math.Max(1, GetAdjustedCopySizeBytes(p.Source))));
                session.TotalBytesToCopy = totalUsedBytes;
                long cumulativeCopiedBeforePartition = 0;
                var estimator = new CloneProgressEstimator();
                var copyStopwatch = Stopwatch.StartNew();

                for (int i = 0; i < plan.DataPartitions.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var targetPart = plan.DataPartitions[i];
                    string srcDrive = targetPart.Source.DriveLetter.TrimEnd('\\');
                    string dstDrive = targetPart.AssignedTempLetter + ":";
                    long partExpectedBytes = Math.Max(1, GetAdjustedCopySizeBytes(targetPart.Source));

                    long initialDestUsedBytes = 0;
                    try
                    {
                        var initInfo = new DriveInfo(dstDrive);
                        if (initInfo.IsReady)
                        {
                            initialDestUsedBytes = Math.Max(0, initInfo.TotalSize - initInfo.AvailableFreeSpace);
                        }
                    }
                    catch { }

                    long robocopyTrackedBytes = 0;

                    session.CurrentOperation = $"A copiar partição {i + 1}/{plan.DataPartitions.Count}: {srcDrive} -> {dstDrive}...";
                    EmitLog(session, progressCallback, $"A executar Robocopy de {srcDrive}\\ para {dstDrive}\\ (Label: {(string.IsNullOrEmpty(targetPart.CleanLabel) ? "Disco Local" : targetPart.CleanLabel)})...");

                    // /BYTES /NC /NDL /NJH /NJS /NP outputs "<bytes> <path>" per file so we track exact copied bytes live
                    // /XJ prevents infinite recursion on Windows junctions; skip transient paging/hibernation files
                    string robocopyArgs = $"\"{srcDrive}\\\\\" \"{dstDrive}\\\\\" /E /COPY:DAT /XJ /R:2 /W:3 /MT:16 /XD \"System Volume Information\" \"$RECYCLE.BIN\" /XF pagefile.sys hiberfil.sys swapfile.sys /BYTES /NC /NDL /NJH /NJS /NP";

                    var copyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var monitorTask = Task.Run(async () =>
                    {
                        while (!copyCts.Token.IsCancellationRequested)
                        {
                            try
                            {
                                long driveDeltaBytes = 0;
                                var dstInfo = new DriveInfo(dstDrive);
                                if (dstInfo.IsReady)
                                {
                                    long currentUsed = Math.Max(0, dstInfo.TotalSize - dstInfo.AvailableFreeSpace);
                                    driveDeltaBytes = Math.Max(0, currentUsed - initialDestUsedBytes);
                                }

                                long roboBytes = Interlocked.Read(ref robocopyTrackedBytes);
                                long partCopied = Math.Max(roboBytes, driveDeltaBytes);
                                long totalCopied = cumulativeCopiedBeforePartition + partCopied;

                                // If actual copied data slightly exceeds initial estimate, adapt totalBytes upwards smoothly
                                if (totalCopied > totalUsedBytes)
                                {
                                    totalUsedBytes = totalCopied;
                                    session.TotalBytesToCopy = totalUsedBytes;
                                }

                                session.BytesCopied = totalCopied;
                                session.ElapsedTime = stopwatch.Elapsed;
                                int pct = (int)Math.Min(95, (double)totalCopied / Math.Max(1, totalUsedBytes) * 95.0);
                                session.PercentComplete = pct;

                                estimator.Update(totalCopied, totalUsedBytes, copyStopwatch.Elapsed.TotalSeconds);
                                session.CurrentSpeedBytesPerSecond = estimator.CurrentSpeedBytesPerSecond;
                                session.EstimatedTimeRemaining = estimator.EstimatedTimeRemaining;

                                progressCallback(session);
                            }
                            catch { }

                            try { await Task.Delay(1000, copyCts.Token); } catch { break; }
                        }
                    }, copyCts.Token);

                    var roboResult = await PowerShellRunner.RunCommandAsync(
                        "robocopy.exe",
                        robocopyArgs,
                        7200000,
                        line =>
                        {
                            long fileBytes = CloneProgressEstimator.TryParseRobocopyFileBytes(line);
                            if (fileBytes > 0)
                            {
                                Interlocked.Add(ref robocopyTrackedBytes, fileBytes);
                            }
                        });
                    copyCts.Cancel();
                    try { await monitorTask; } catch { }

                    // Robocopy exit codes 0-7 indicate success (with minor skipped/extra info); >= 8 indicates errors
                    if (roboResult.ExitCode >= 8)
                    {
                        EmitLog(session, progressCallback, $"[WARNING] Robocopy em {srcDrive} -> {dstDrive} terminou com código {roboResult.ExitCode}. Alguns ficheiros em uso pelo sistema podem ter sido ignorados.");
                    }
                    else
                    {
                        EmitLog(session, progressCallback, $"Cópia de {srcDrive} -> {dstDrive} concluída (código Robocopy: {roboResult.ExitCode}).");
                    }

                    cumulativeCopiedBeforePartition += Math.Max(partExpectedBytes, Interlocked.Read(ref robocopyTrackedBytes));
                }

                // Step 3: Configure Windows Bootloader (UEFI or CSM)
                if (plan.IsWindowsDisk)
                {
                    var osPart = plan.DataPartitions.FirstOrDefault(p => p.Source.IsWindowsOs) ?? plan.DataPartitions[0];
                    session.CurrentOperation = $"A configurar arranque do Windows ({BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)})...";
                    session.PercentComplete = 96;
                    progressCallback(session);

                    bool bootOk = await DiskBootAndResizeHelper.ConfigureWindowsBootAsync(
                        osPart.AssignedTempLetter,
                        plan.BootPartitionTempLetter,
                        resolvedBoot,
                        msg => EmitLog(session, progressCallback, msg));

                    if (!bootOk)
                    {
                        EmitLog(session, progressCallback, "[WARNING] Os ficheiros foram copiados, mas a configuração automática do arranque devolveu um aviso. Verifique os logs.");
                    }
                }

                session.BytesCopied = totalUsedBytes;
                session.PercentComplete = 100;
                session.ElapsedTime = stopwatch.Elapsed;
                session.EstimatedTimeRemaining = TimeSpan.Zero;
                session.Status = "Completed";
                session.CurrentOperation = $"Clonagem concluída ({BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)} | Auto-ajuste: {(options.ResizePartitions ? "Sim" : "Não")})!";
                EmitLog(session, progressCallback, "Processo finalizado com sucesso.");
                return true;
            }
            catch (OperationCanceledException)
            {
                session.Status = "Cancelled";
                session.CurrentOperation = "Clonagem cancelada pelo utilizador.";
                EmitLog(session, progressCallback, "[WARNING] Operação cancelada.");
                return false;
            }
            catch (Exception ex)
            {
                EmitLog(session, progressCallback, $"[ERROR] Falha na clonagem: {ex.Message}");
                return false;
            }
        }

        private static long GetAdjustedCopySizeBytes(SourcePartitionSpec spec)
        {
            long size = Math.Max(1, spec.UsedSizeBytes);
            if (string.IsNullOrWhiteSpace(spec.DriveLetter)) return size;

            string root = spec.DriveLetter.TrimEnd('\\') + "\\";
            string[] excludedRootFiles = { "pagefile.sys", "hiberfil.sys", "swapfile.sys" };
            foreach (var f in excludedRootFiles)
            {
                try
                {
                    var fi = new FileInfo(Path.Combine(root, f));
                    if (fi.Exists)
                    {
                        size -= fi.Length;
                    }
                }
                catch { }
            }

            return Math.Max(1, size);
        }

        private List<SourcePartitionSpec> QuerySourcePartitions(int sourceDiskIndex)
        {
            var result = new List<SourcePartitionSpec>();
            try
            {
                string assocQuery = $"SELECT * FROM Win32_DiskPartition WHERE DiskIndex = {sourceDiskIndex}";
                using (var searcher = new ManagementObjectSearcher(assocQuery))
                using (var collection = searcher.Get())
                {
                    var orderedParts = new List<(long Offset, ManagementObject Part)>();
                    foreach (ManagementObject part in collection)
                    {
                        long off = part["StartingOffset"] != null ? Convert.ToInt64(part["StartingOffset"]) : 0;
                        orderedParts.Add((off, part));
                    }

                    foreach (var (_, part) in orderedParts.OrderBy(p => p.Offset))
                    {
                        string partitionDeviceID = part["DeviceID"]?.ToString() ?? string.Empty;
                        long partSize = part["Size"] != null ? Convert.ToInt64(part["Size"]) : 0;

                        string logicalQuery = $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partitionDeviceID}'}} WHERE AssocClass = Win32_LogicalDiskToPartition";
                        using (var logicalSearcher = new ManagementObjectSearcher(logicalQuery))
                        using (var logicalCollection = logicalSearcher.Get())
                        {
                            foreach (ManagementObject ld in logicalCollection)
                            {
                                string? letter = ld["DeviceID"]?.ToString();
                                if (string.IsNullOrWhiteSpace(letter)) continue;

                                string label = ld["VolumeName"]?.ToString()?.Trim() ?? string.Empty;
                                string fs = ld["FileSystem"]?.ToString() ?? "NTFS";
                                long totalSize = ld["Size"] != null ? Convert.ToInt64(ld["Size"]) : partSize;
                                long freeSpace = ld["FreeSpace"] != null ? Convert.ToInt64(ld["FreeSpace"]) : 0;
                                long usedSize = Math.Max(0, totalSize - freeSpace);

                                bool hasWindows = false;
                                try
                                {
                                    var dInfo = new DriveInfo(letter);
                                    if (dInfo.IsReady)
                                    {
                                        if (string.IsNullOrEmpty(label) && !string.IsNullOrWhiteSpace(dInfo.VolumeLabel))
                                            label = dInfo.VolumeLabel.Trim();
                                        fs = dInfo.DriveFormat;
                                        totalSize = dInfo.TotalSize;
                                        usedSize = Math.Max(0, dInfo.TotalSize - dInfo.TotalFreeSpace);
                                    }
                                    hasWindows = Directory.Exists(Path.Combine(letter + "\\", "Windows"));
                                }
                                catch { }

                                result.Add(new SourcePartitionSpec
                                {
                                    DriveLetter = letter,
                                    Label = label,
                                    FileSystem = fs,
                                    OriginalSizeBytes = totalSize,
                                    UsedSizeBytes = usedSize,
                                    IsWindowsOs = hasWindows
                                });
                            }
                        }
                    }
                }
            }
            catch { }

            return result;
        }

        private void RunIntelligentSimulation(
            CloneOptions options,
            Action<CloneSession> progressCallback,
            CancellationToken cancellationToken,
            CloneSession session)
        {
            BootMode detectedBoot = BootEnvironmentHelper.GetCurrentBootMode();
            BootMode resolvedBoot = BootEnvironmentHelper.ResolveBootMode(options.TargetBootMode);

            long srcBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.SourceDiskIndex);
            long dstBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.DestinationDiskIndex);
            if (srcBytes <= 0) srcBytes = 512L * 1024 * 1024 * 1024;
            if (dstBytes <= 0) dstBytes = 1024L * 1024 * 1024 * 1024;

            var simSources = QuerySourcePartitions(options.SourceDiskIndex);
            if (simSources.Count == 0)
            {
                simSources.Add(new SourcePartitionSpec
                {
                    DriveLetter = "C:",
                    Label = "Windows",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = srcBytes - (300L * 1024 * 1024),
                    UsedSizeBytes = (long)(srcBytes * 0.35),
                    IsWindowsOs = true
                });
            }

            bool isWin = simSources.Any(p => p.IsWindowsOs);
            var plan = PartitionLayoutPlanner.BuildPlan(simSources, dstBytes, resolvedBoot, options.ResizePartitions, isWin);

            session.CurrentOperation = "A analisar arranque do Windows e tabela de partições (Simulação)...";
            EmitLog(session, progressCallback, $"[SIMULAÇÃO] Arranque do Windows detetado: {BootEnvironmentHelper.GetBootModeDisplayName(detectedBoot)}");
            EmitLog(session, progressCallback, $"[SIMULAÇÃO] Modo de arranque do clone: {BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)}");
            EmitLog(session, progressCallback, $"[SIMULAÇÃO] Origem: {srcBytes / (1024.0 * 1024.0 * 1024.0):F1} GB -> Destino: {dstBytes / (1024.0 * 1024.0 * 1024.0):F1} GB | Auto-ajuste: {(options.ResizePartitions ? "ATIVADO" : "DESATIVADO")}");

            if (plan.IsValid)
            {
                foreach (var p in plan.DataPartitions)
                {
                    EmitLog(session, progressCallback,
                        $"[SIMULAÇÃO] Partição {p.Source.DriveLetter}: {p.Source.OriginalSizeBytes / (1024.0 * 1024.0 * 1024.0):F1} GB -> {p.TargetSizeBytes / (1024.0 * 1024.0 * 1024.0):F1} GB ({plan.PartitionStyle})");
                }
            }
            else
            {
                EmitLog(session, progressCallback, $"[SIMULAÇÃO] Aviso de validação: {plan.ValidationError}");
            }

            Thread.Sleep(900);

            long usedBytes = Math.Max(10L * 1024 * 1024 * 1024, Math.Min(40L * 1024 * 1024 * 1024, simSources.Sum(s => s.UsedSizeBytes)));
            session.TotalBytesToCopy = usedBytes;
            session.CurrentOperation = "A calcular mapa de clusters utilizados...";
            progressCallback(session);
            Thread.Sleep(600);

            var stopwatch = Stopwatch.StartNew();
            long copied = 0;
            long step = Math.Max(32L * 1024 * 1024, usedBytes / 120);

            while (copied < usedBytes)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    session.Status = "Cancelled";
                    session.CurrentOperation = "Clonagem inteligente cancelada pelo utilizador.";
                    progressCallback(session);
                    return;
                }

                Thread.Sleep(15);
                copied += step;
                if (copied > usedBytes) copied = usedBytes;

                session.BytesCopied = copied;
                session.PercentComplete = (int)Math.Min(96, (double)copied / usedBytes * 96);
                session.ElapsedTime = stopwatch.Elapsed;

                double secs = stopwatch.Elapsed.TotalSeconds;
                if (secs > 0)
                {
                    session.CurrentSpeedBytesPerSecond = copied / secs;
                    long remaining = usedBytes - copied;
                    session.EstimatedTimeRemaining = TimeSpan.FromSeconds(remaining / Math.Max(1, session.CurrentSpeedBytesPerSecond));
                }

                session.CurrentOperation = $"A copiar clusters alocados: {(copied / (1024 * 1024))} MB / {(usedBytes / (1024 * 1024))} MB";
                progressCallback(session);
            }

            // Simulate boot setup
            string bootCmd = resolvedBoot == BootMode.Uefi
                ? "bcdboot T:\\Windows /s S: /f UEFI"
                : "bcdboot T:\\Windows /s S: /f BIOS + bootsect /nt60 S: /mbr /force";
            session.CurrentOperation = $"A configurar arranque ({BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)})...";
            EmitLog(session, progressCallback, $"[SIMULAÇÃO] Comando de arranque: {bootCmd}");
            Thread.Sleep(500);

            session.PercentComplete = 100;
            session.EstimatedTimeRemaining = TimeSpan.Zero;
            session.Status = "Completed";
            session.CurrentOperation = $"Simulação concluída ({BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)} | Auto-ajuste: {(options.ResizePartitions ? "Sim" : "Não")})!";
            progressCallback(session);
        }

        // Custom volume bitmap parsing structure for reference/native invocation
        private bool GetVolumeBitmap(IntPtr hVolume, out byte[]? bitmapBuffer)
        {
            bitmapBuffer = null;
            uint bytesReturned;

            var input = new DiskWin32.STARTING_LCN_INPUT_BUFFER { StartingLcn = 0 };
            int bufferSize = 1024 * 1024;
            IntPtr outputPtr = Marshal.AllocHGlobal(bufferSize);

            try
            {
                bool success = DiskWin32.DeviceIoControl(
                    hVolume,
                    DiskWin32.FSCTL_GET_VOLUME_BITMAP,
                    ref input,
                    (uint)Marshal.SizeOf(input),
                    outputPtr,
                    (uint)bufferSize,
                    out bytesReturned,
                    IntPtr.Zero);

                if (success)
                {
                    bitmapBuffer = new byte[bytesReturned];
                    Marshal.Copy(outputPtr, bitmapBuffer, 0, (int)bytesReturned);
                    return true;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(outputPtr);
            }

            return false;
        }
    }
}
