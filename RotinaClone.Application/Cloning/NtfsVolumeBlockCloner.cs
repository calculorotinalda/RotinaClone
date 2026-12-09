using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using RotinaClone.Infrastructure.Native;

namespace RotinaClone.Application.Cloning
{
    /// <summary>
    /// Tier 1: Bit-for-bit NTFS Smart Volume Block Cloner using FSCTL_GET_VOLUME_BITMAP.
    /// Copies ONLY allocated clusters (preserving 100% of hidden folders, AppX/MSIX packages,
    /// WindowsApps ACLs, TrustedInstaller owners, AppExecLink reparse points, hardlinks, EAs, and ADS),
    /// then automatically extends the NTFS filesystem if the target partition is larger (e.g. 512GB -> 1TB).
    /// </summary>
    public static class NtfsVolumeBlockCloner
    {
        private const int MaxChunkBytes = 4 * 1024 * 1024; // 4 MiB contiguous transfer runs
        private const int ERROR_MORE_DATA = 234;
        private const uint FILE_BEGIN = 0;

        public static async Task<(bool Success, long BytesCopied, string Message)> CloneVolumeAsync(
            string sourceVolumePath, // e.g. "\\\\.\\D:" or "\\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy1"
            string destDriveLetter,  // e.g. "Y:"
            bool expandFilesystemAfterClone,
            Action<long, long, string> progressCallback,
            Action<string> log,
            CancellationToken cancellationToken)
        {
            string dstLetter = destDriveLetter.TrimEnd('\\', ':');
            string destVolumePath = $"\\\\.\\{dstLetter}:";

            return await Task.Run(async () =>
            {
                IntPtr hSource = DiskWin32.INVALID_HANDLE_VALUE;
                IntPtr hDest = DiskWin32.INVALID_HANDLE_VALUE;
                bool destLocked = false;

                try
                {
                    hSource = DiskWin32.CreateFile(
                        sourceVolumePath,
                        DiskWin32.GENERIC_READ,
                        DiskWin32.FILE_SHARE_READ | DiskWin32.FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        DiskWin32.OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    if (hSource == DiskWin32.INVALID_HANDLE_VALUE || hSource == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        return (false, 0L, $"Não foi possível abrir o volume de origem '{sourceVolumePath}' para leitura direta (Win32={err}).");
                    }

                    // Allow reading up to the backup NTFS boot sector at the very end of the volume
                    DiskWin32.DeviceIoControl(hSource, DiskWin32.FSCTL_ALLOW_EXTENDED_DASD_IO, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

                    if (!TryGetNtfsVolumeData(hSource, out var ntfsData) || ntfsData.BytesPerCluster == 0 || ntfsData.TotalClusters <= 0)
                    {
                        return (false, 0L, "Não foi possível obter os metadados NTFS (FSCTL_GET_NTFS_VOLUME_DATA) da origem.");
                    }

                    long bytesPerCluster = ntfsData.BytesPerCluster;
                    long totalClusters = ntfsData.TotalClusters;
                    long sourceVolumeTotalBytes = (ntfsData.NumberSectors + 1) * ntfsData.BytesPerSector;

                    log($"[NTFS-BLOCK] Volume NTFS detetado: {totalClusters} clusters × {bytesPerCluster} bytes (Total: {sourceVolumeTotalBytes / (1024.0 * 1024.0 * 1024.0):F2} GB). A ler bitmap de clusters alocados...");

                    // Read complete cluster allocation bitmap across the entire volume
                    var runs = ReadAllocatedRuns(hSource, totalClusters, out long totalAllocatedClusters, cancellationToken);
                    if (runs == null || runs.Count == 0)
                    {
                        return (false, 0L, "Falha ao ler o bitmap de clusters alocados (FSCTL_GET_VOLUME_BITMAP).");
                    }

                    long totalAllocatedBytes = totalAllocatedClusters * bytesPerCluster;
                    log($"[NTFS-BLOCK] Bitmap lido: {runs.Count} blocos contíguos ({totalAllocatedBytes / (1024.0 * 1024.0 * 1024.0):F2} GB alocados). A bloquear volume destino {dstLetter}:...");

                    hDest = DiskWin32.CreateFile(
                        destVolumePath,
                        DiskWin32.GENERIC_READ | DiskWin32.GENERIC_WRITE,
                        DiskWin32.FILE_SHARE_READ | DiskWin32.FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        DiskWin32.OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    if (hDest == DiskWin32.INVALID_HANDLE_VALUE || hDest == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        return (false, 0L, $"Não foi possível abrir o volume de destino {dstLetter}: para escrita direta (Win32={err}).");
                    }

                    DiskWin32.DeviceIoControl(hDest, DiskWin32.FSCTL_ALLOW_EXTENDED_DASD_IO, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

                    if (!DiskWin32.DeviceIoControl(hDest, DiskWin32.FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        return (false, 0L, $"Não foi possível bloquear o volume destino {dstLetter}: (Win32={err}).");
                    }
                    destLocked = true;

                    if (!DiskWin32.DeviceIoControl(hDest, DiskWin32.FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        return (false, 0L, $"Não foi possível desmontar o volume destino {dstLetter}: (Win32={err}).");
                    }

                    long maxClustersPerChunk = Math.Max(1, MaxChunkBytes / bytesPerCluster);
                    byte[] buffer = new byte[maxClustersPerChunk * bytesPerCluster];
                    long bytesCopied = 0;
                    var uiTimer = Stopwatch.StartNew();

                    foreach (var (startLcn, clusterCount) in runs)
                    {
                        long remainingClusters = clusterCount;
                        long currentLcn = startLcn;

                        while (remainingClusters > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            long chunkClusters = Math.Min(remainingClusters, maxClustersPerChunk);
                            uint chunkBytes = (uint)(chunkClusters * bytesPerCluster);
                            long byteOffset = currentLcn * bytesPerCluster;

                            if (!DiskWin32.SetFilePointerEx(hSource, byteOffset, out _, FILE_BEGIN) ||
                                !DiskWin32.ReadFile(hSource, buffer, chunkBytes, out uint bytesRead, IntPtr.Zero) ||
                                bytesRead == 0)
                            {
                                int err = Marshal.GetLastWin32Error();
                                return (false, bytesCopied, $"Erro ao ler bloco NTFS na origem no offset {byteOffset} (Win32={err}).");
                            }

                            if (!DiskWin32.SetFilePointerEx(hDest, byteOffset, out _, FILE_BEGIN) ||
                                !DiskWin32.WriteFile(hDest, buffer, bytesRead, out uint bytesWritten, IntPtr.Zero) ||
                                bytesWritten != bytesRead)
                            {
                                int err = Marshal.GetLastWin32Error();
                                return (false, bytesCopied, $"Erro ao gravar bloco NTFS no destino no offset {byteOffset} (Win32={err}).");
                            }

                            bytesCopied += bytesWritten;
                            currentLcn += chunkClusters;
                            remainingClusters -= chunkClusters;

                            if (uiTimer.ElapsedMilliseconds >= 400)
                            {
                                uiTimer.Restart();
                                progressCallback(bytesCopied, totalAllocatedBytes,
                                    $"Clonagem NTFS por blocos: {bytesCopied / (1024 * 1024)} MB / {totalAllocatedBytes / (1024 * 1024)} MB");
                            }
                        }
                    }

                    // Also copy the NTFS backup boot sector located at NumberSectors * BytesPerSector
                    long backupBootOffset = ntfsData.NumberSectors * ntfsData.BytesPerSector;
                    if (backupBootOffset > 0)
                    {
                        byte[] sectorBuf = new byte[ntfsData.BytesPerSector];
                        if (DiskWin32.SetFilePointerEx(hSource, backupBootOffset, out _, FILE_BEGIN) &&
                            DiskWin32.ReadFile(hSource, sectorBuf, ntfsData.BytesPerSector, out uint readSec, IntPtr.Zero) &&
                            readSec == ntfsData.BytesPerSector &&
                            DiskWin32.SetFilePointerEx(hDest, backupBootOffset, out _, FILE_BEGIN))
                        {
                            DiskWin32.WriteFile(hDest, sectorBuf, readSec, out _, IntPtr.Zero);
                        }
                    }

                    DiskWin32.FlushFileBuffers(hDest);
                    progressCallback(totalAllocatedBytes, totalAllocatedBytes, "Cópia de blocos NTFS concluída. A remontar volume...");

                    // Unlock & close handles so Windows remounts the newly cloned NTFS filesystem cleanly
                    DiskWin32.DeviceIoControl(hDest, DiskWin32.FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                    destLocked = false;
                    DiskWin32.CloseHandle(hDest);
                    hDest = DiskWin32.INVALID_HANDLE_VALUE;
                    DiskWin32.CloseHandle(hSource);
                    hSource = DiskWin32.INVALID_HANDLE_VALUE;

                    // Give Windows a moment to remount the cloned volume
                    await Task.Delay(1500, cancellationToken);

                    // If destination partition is larger than source NTFS volume (e.g. 512GB -> 1TB), expand NTFS filesystem!
                    if (expandFilesystemAfterClone)
                    {
                        log($"[NTFS-BLOCK] A expandir o sistema de ficheiros NTFS em {dstLetter}: para preencher toda a nova partição...");
                        await ExtendNtfsFilesystemAsync(dstLetter, log);
                    }

                    log($"[NTFS-BLOCK] Clonagem NTFS fiel concluída ({totalAllocatedBytes / (1024.0 * 1024.0 * 1024.0):F2} GB copiados bit-a-bit).");
                    return (true, totalAllocatedBytes, "Clonagem NTFS por blocos concluída com sucesso.");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (false, 0L, $"Exceção na clonagem por blocos NTFS: {ex.Message}");
                }
                finally
                {
                    if (destLocked && hDest != DiskWin32.INVALID_HANDLE_VALUE && hDest != IntPtr.Zero)
                    {
                        DiskWin32.DeviceIoControl(hDest, DiskWin32.FSCTL_UNLOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                    }
                    if (hDest != DiskWin32.INVALID_HANDLE_VALUE && hDest != IntPtr.Zero)
                    {
                        DiskWin32.CloseHandle(hDest);
                    }
                    if (hSource != DiskWin32.INVALID_HANDLE_VALUE && hSource != IntPtr.Zero)
                    {
                        DiskWin32.CloseHandle(hSource);
                    }
                }
            }, cancellationToken);
        }

        private static bool TryGetNtfsVolumeData(IntPtr hVolume, out DiskWin32.NTFS_VOLUME_DATA_BUFFER data)
        {
            data = default;
            int size = Marshal.SizeOf<DiskWin32.NTFS_VOLUME_DATA_BUFFER>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                bool ok = DiskWin32.DeviceIoControl(
                    hVolume,
                    DiskWin32.FSCTL_GET_NTFS_VOLUME_DATA,
                    IntPtr.Zero,
                    0,
                    ptr,
                    (uint)size,
                    out uint returned,
                    IntPtr.Zero);

                if (ok && returned >= size)
                {
                    data = Marshal.PtrToStructure<DiskWin32.NTFS_VOLUME_DATA_BUFFER>(ptr);
                    return true;
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static List<(long StartLcn, long ClusterCount)>? ReadAllocatedRuns(
            IntPtr hVolume,
            long totalClusters,
            out long totalAllocatedClusters,
            CancellationToken cancellationToken)
        {
            totalAllocatedClusters = 0;
            var runs = new List<(long StartLcn, long ClusterCount)>();

            const int headerSize = 16; // StartingLcn (8) + BitmapSize (8)
            const int chunkBitmapBytes = 1024 * 1024; // 1 MiB -> covers 8,388,608 clusters (~32 GiB per call)
            int outSize = headerSize + chunkBitmapBytes;
            IntPtr outPtr = Marshal.AllocHGlobal(outSize);
            byte[] managed = new byte[chunkBitmapBytes];

            long nextLcn = 0;
            bool inRun = false;
            long runStart = 0;
            long runLen = 0;

            try
            {
                while (nextLcn < totalClusters)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var input = new DiskWin32.STARTING_LCN_INPUT_BUFFER { StartingLcn = nextLcn };
                    bool ok = DiskWin32.DeviceIoControl(
                        hVolume,
                        DiskWin32.FSCTL_GET_VOLUME_BITMAP,
                        ref input,
                        (uint)Marshal.SizeOf(input),
                        outPtr,
                        (uint)outSize,
                        out uint bytesReturned,
                        IntPtr.Zero);

                    int err = ok ? 0 : Marshal.GetLastWin32Error();
                    if (!ok && err != ERROR_MORE_DATA)
                    {
                        return null;
                    }

                    if (bytesReturned <= headerSize)
                    {
                        break;
                    }

                    long startingLcn = Marshal.ReadInt64(outPtr, 0);
                    long bitmapSizeClusters = Marshal.ReadInt64(outPtr, 8);
                    int bitmapBytesAvailable = (int)Math.Min(chunkBitmapBytes, bytesReturned - headerSize);
                    long clustersInThisCall = Math.Min(bitmapSizeClusters, (long)bitmapBytesAvailable * 8L);

                    Marshal.Copy(IntPtr.Add(outPtr, headerSize), managed, 0, bitmapBytesAvailable);

                    for (long bitIdx = 0; bitIdx < clustersInThisCall; bitIdx++)
                    {
                        long actualLcn = startingLcn + bitIdx;
                        if (actualLcn >= totalClusters) break;

                        bool allocated = (managed[bitIdx >> 3] & (1 << (int)(bitIdx & 7))) != 0;
                        if (allocated)
                        {
                            totalAllocatedClusters++;
                            if (!inRun)
                            {
                                inRun = true;
                                runStart = actualLcn;
                                runLen = 1;
                            }
                            else
                            {
                                runLen++;
                            }
                        }
                        else if (inRun)
                        {
                            runs.Add((runStart, runLen));
                            inRun = false;
                            runLen = 0;
                        }
                    }

                    nextLcn = startingLcn + clustersInThisCall;
                    if (ok || clustersInThisCall <= 0)
                    {
                        break;
                    }
                }

                if (inRun && runLen > 0)
                {
                    runs.Add((runStart, runLen));
                }

                return runs;
            }
            finally
            {
                Marshal.FreeHGlobal(outPtr);
            }
        }

        private static async Task ExtendNtfsFilesystemAsync(string driveLetter, Action<string> log)
        {
            string scriptPath = Path.Combine(Path.GetTempPath(), $"rotinaclone_extendfs_{Guid.NewGuid():N}.txt");
            try
            {
                File.WriteAllText(scriptPath, $"rescan\r\nselect volume {driveLetter}\r\nextend filesystem\r\n");
                var dp = await PowerShellRunner.RunCommandAsync("diskpart.exe", $"/s \"{scriptPath}\"", 60000);
                if (dp.ExitCode == 0)
                {
                    log($"[NTFS-BLOCK] Sistema de ficheiros NTFS em {driveLetter}: expandido com sucesso!");
                }
                else
                {
                    // Try standard extend as fallback
                    File.WriteAllText(scriptPath, $"select volume {driveLetter}\r\nextend\r\n");
                    var dp2 = await PowerShellRunner.RunCommandAsync("diskpart.exe", $"/s \"{scriptPath}\"", 60000);
                    if (dp2.ExitCode == 0)
                    {
                        log($"[NTFS-BLOCK] Volume {driveLetter}: expandido com sucesso via diskpart extend.");
                    }
                    else
                    {
                        log($"[WARNING] Aviso ao expandir NTFS em {driveLetter}:: {dp.Output.Trim()}");
                    }
                }
            }
            catch (Exception ex)
            {
                log($"[WARNING] Falha ao expandir NTFS em {driveLetter}:: {ex.Message}");
            }
            finally
            {
                try { File.Delete(scriptPath); } catch { }
            }
        }
    }
}
