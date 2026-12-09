using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using RotinaClone.Domain.Models;
using RotinaClone.Infrastructure.Native;

namespace RotinaClone.Application.Cloning
{
    public class SectorCloner
    {
        private const int BufferSize = 2 * 1024 * 1024; // 2MB dynamic buffer

        public async Task ExecuteAsync(
            CloneOptions options,
            Action<CloneSession> progressCallback,
            CancellationToken cancellationToken)
        {
            var session = new CloneSession
            {
                Status = "Running",
                CurrentOperation = "A inicializar discos..."
            };
            progressCallback(session);

            await Task.Run(async () =>
            {
                if (options.HasSelectivePartitions)
                {
                    EmitLog(session, progressCallback, "[INFO] Clonagem seletiva de partições ativa: a redirecionar para Clonagem Inteligente para copiar apenas as partições selecionadas.");
                    var smart = new IntelligentCloner();
                    await smart.ExecuteAsync(options, progressCallback, cancellationToken);
                    return;
                }

                string sourcePath = $"\\\\.\\PhysicalDrive{options.SourceDiskIndex}";
                string destPath = $"\\\\.\\PhysicalDrive{options.DestinationDiskIndex}";

                if (options.IsSimulation)
                {
                    RunSimulation(options, progressCallback, cancellationToken, session);
                    return;
                }

                try
                {
                    BootMode detectedBoot = BootEnvironmentHelper.GetCurrentBootMode();
                    BootMode resolvedBoot = BootEnvironmentHelper.ResolveBootMode(options.TargetBootMode);

                    long sourceBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.SourceDiskIndex);
                    long destBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.DestinationDiskIndex);

                    if (sourceBytes <= 0)
                    {
                        sourceBytes = GetPhysicalDiskSizeFallback(options.SourceDiskIndex);
                    }

                    EmitLog(session, progressCallback, $"Arranque detetado do Windows: {BootEnvironmentHelper.GetBootModeDisplayName(detectedBoot)}");
                    EmitLog(session, progressCallback, $"Modo de arranque alvo: {BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)}");
                    EmitLog(session, progressCallback, $"Origem: {sourceBytes / (1024.0 * 1024.0 * 1024.0):F1} GB | Destino: {destBytes / (1024.0 * 1024.0 * 1024.0):F1} GB | Auto-ajuste: {(options.ResizePartitions ? "ATIVADO" : "DESATIVADO")}");

                    if (destBytes > 0 && destBytes < sourceBytes)
                    {
                        EmitLog(session, progressCallback, "[WARNING] O disco de destino é menor que o disco de origem para cópia setor a setor. A redirecionar para Clonagem Inteligente com auto-ajuste...");
                        var cloner = new IntelligentCloner();
                        await cloner.ExecuteAsync(options, progressCallback, cancellationToken);
                        return;
                    }

                    session.CurrentOperation = "A aceder diretamente aos setores dos discos...";
                    session.TotalBytesToCopy = sourceBytes;
                    progressCallback(session);

                    using (FileStream fsSource = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize, true))
                    using (FileStream fsDest = new FileStream(destPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, BufferSize, true))
                    {
                        byte[] buffer = new byte[BufferSize];
                        long totalBytesCopied = 0;

                        var stopwatch = Stopwatch.StartNew();
                        var uiTimer = Stopwatch.StartNew();
                        var estimator = new CloneProgressEstimator();

                        while (totalBytesCopied < sourceBytes)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            int bytesToRead = (int)Math.Min(BufferSize, sourceBytes - totalBytesCopied);
                            int bytesRead = fsSource.Read(buffer, 0, bytesToRead);
                            if (bytesRead == 0) break;

                            fsDest.Write(buffer, 0, bytesRead);
                            totalBytesCopied += bytesRead;

                            if (uiTimer.ElapsedMilliseconds >= 500 || totalBytesCopied >= sourceBytes)
                            {
                                uiTimer.Restart();
                                estimator.Update(totalBytesCopied, sourceBytes, stopwatch.Elapsed.TotalSeconds);
                                session.CurrentSpeedBytesPerSecond = estimator.CurrentSpeedBytesPerSecond;
                                session.EstimatedTimeRemaining = estimator.EstimatedTimeRemaining;

                                session.BytesCopied = totalBytesCopied;
                                int maxPct = (options.ResizePartitions && destBytes > sourceBytes) ? 95 : 100;
                                session.PercentComplete = (int)Math.Min(maxPct, (double)totalBytesCopied / sourceBytes * maxPct);
                                session.ElapsedTime = stopwatch.Elapsed;
                                session.CurrentOperation = $"A copiar bloco: {totalBytesCopied / (1024 * 1024)} MB / {sourceBytes / (1024 * 1024)} MB";

                                progressCallback(session);
                            }
                        }

                        fsDest.Flush();
                    }

                    // Auto-resize partition to fit larger destination disk (e.g. 512GB -> 1TB)
                    if (options.ResizePartitions && destBytes > sourceBytes + (16L * 1024 * 1024))
                    {
                        session.CurrentOperation = $"A auto-ajustar partição para a nova capacidade ({destBytes / (1024.0 * 1024.0 * 1024.0):F1} GB)...";
                        session.PercentComplete = 97;
                        progressCallback(session);

                        await DiskBootAndResizeHelper.ExpandDestinationPartitionsAsync(
                            options.DestinationDiskIndex,
                            resolvedBoot,
                            msg => EmitLog(session, progressCallback, msg));
                    }

                    session.PercentComplete = 100;
                    session.EstimatedTimeRemaining = TimeSpan.Zero;
                    session.Status = "Completed";
                    session.CurrentOperation = $"Clonagem setor a setor concluída ({BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)})!";
                    progressCallback(session);
                }
                catch (OperationCanceledException)
                {
                    session.Status = "Cancelled";
                    session.CurrentOperation = "Clonagem cancelada pelo utilizador.";
                    progressCallback(session);
                }
                catch (Exception ex)
                {
                    EmitLog(session, progressCallback, $"[WARNING] Cópia direta de setores falhou: {ex.Message}. A tentar clonagem inteligente (com suporte a {BootEnvironmentHelper.GetBootModeDisplayName(BootEnvironmentHelper.ResolveBootMode(options.TargetBootMode))})...");
                    var cloner = new IntelligentCloner();
                    await cloner.ExecuteAsync(options, progressCallback, cancellationToken);
                }
            }, cancellationToken);
        }

        private void EmitLog(CloneSession session, Action<CloneSession> progressCallback, string message)
        {
            session.LogMessage = message;
            progressCallback(session);
            session.LogMessage = string.Empty;
        }

        private void RunSimulation(
            CloneOptions options,
            Action<CloneSession> progressCallback,
            CancellationToken cancellationToken,
            CloneSession session)
        {
            BootMode detectedBoot = BootEnvironmentHelper.GetCurrentBootMode();
            BootMode resolvedBoot = BootEnvironmentHelper.ResolveBootMode(options.TargetBootMode);

            long sourceBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.SourceDiskIndex);
            long destBytes = DiskBootAndResizeHelper.GetPhysicalDiskSizeBytes(options.DestinationDiskIndex);
            if (sourceBytes <= 0) sourceBytes = 512L * 1024 * 1024 * 1024;
            if (destBytes <= 0) destBytes = 1024L * 1024 * 1024 * 1024;

            session.CurrentOperation = "A executar em Modo Simulação de Segurança...";
            EmitLog(session, progressCallback, $"[SIMULAÇÃO] Arranque do Windows detetado: {BootEnvironmentHelper.GetBootModeDisplayName(detectedBoot)}");
            EmitLog(session, progressCallback, $"[SIMULAÇÃO] Modo de arranque alvo: {BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)}");
            EmitLog(session, progressCallback, $"[SIMULAÇÃO] Auto-ajuste de disco: {(options.ResizePartitions ? "ATIVADO" : "DESATIVADO")} ({sourceBytes / (1024.0 * 1024.0 * 1024.0):F1} GB -> {destBytes / (1024.0 * 1024.0 * 1024.0):F1} GB)");
            Thread.Sleep(800);

            long simTotal = Math.Min(sourceBytes, 40L * 1024 * 1024 * 1024);
            session.TotalBytesToCopy = simTotal;

            var stopwatch = Stopwatch.StartNew();
            long copied = 0;
            long step = Math.Max(32L * 1024 * 1024, simTotal / 120);

            using (SHA256 sha = SHA256.Create())
            {
                byte[] mockBuffer = new byte[8192];
                new Random().NextBytes(mockBuffer);

                while (copied < simTotal)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        session.Status = "Cancelled";
                        session.CurrentOperation = "Clonagem cancelada pelo utilizador.";
                        progressCallback(session);
                        return;
                    }

                    Thread.Sleep(15);
                    copied += step;
                    if (copied > simTotal) copied = simTotal;

                    if (options.VerifyIntegrity)
                    {
                        sha.ComputeHash(mockBuffer);
                    }

                    session.BytesCopied = copied;
                    session.PercentComplete = (int)Math.Min(95, (double)copied / simTotal * 95);
                    session.ElapsedTime = stopwatch.Elapsed;

                    double secs = stopwatch.Elapsed.TotalSeconds;
                    if (secs > 0)
                    {
                        session.CurrentSpeedBytesPerSecond = copied / secs;
                        long remaining = simTotal - copied;
                        session.EstimatedTimeRemaining = TimeSpan.FromSeconds(remaining / Math.Max(1, session.CurrentSpeedBytesPerSecond));
                    }

                    session.CurrentOperation = $"A clonar setores: {(copied / (1024 * 1024))} MB / {(simTotal / (1024 * 1024))} MB";
                    progressCallback(session);
                }
            }

            if (options.ResizePartitions && destBytes > sourceBytes)
            {
                session.CurrentOperation = $"[SIMULAÇÃO] A expandir partição de {sourceBytes / (1024.0 * 1024.0 * 1024.0):F1} GB para {destBytes / (1024.0 * 1024.0 * 1024.0):F1} GB...";
                EmitLog(session, progressCallback, $"[SIMULAÇÃO] Update-Disk + Resize-Partition ({resolvedBoot}): expansão automática concluída!");
                Thread.Sleep(500);
            }

            session.PercentComplete = 100;
            session.EstimatedTimeRemaining = TimeSpan.Zero;
            session.Status = "Completed";
            session.CurrentOperation = $"Simulação concluída ({BootEnvironmentHelper.GetBootModeDisplayName(resolvedBoot)} | Auto-ajuste: {(options.ResizePartitions ? "Sim" : "Não")})!";
            progressCallback(session);
        }

        private long GetPhysicalDiskSizeFallback(int diskIndex)
        {
            try
            {
                string path = $"\\\\.\\PhysicalDrive{diskIndex}";
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    return fs.Length;
                }
            }
            catch
            {
                return 120L * 1024 * 1024 * 1024;
            }
        }
    }
}
