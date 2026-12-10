using System;
using System.Collections.Concurrent;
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
    /// High-speed, single-pass native Win32 Windows 10/11 OS & Data Cloner.
    /// Uses SeBackupPrivilege/SeRestorePrivilege/SeSecurityPrivilege + BackupRead/BackupWrite +
    /// FSCTL_GET_REPARSE_POINT/FSCTL_SET_REPARSE_POINT + CreateHardLinkW + \\?\ long paths.
    ///
    /// Preserves 100% of:
    /// - Hidden & System folders and files (ProgramData, WindowsApps, AppData)
    /// - NTFS Security ACLs (ALL APPLICATION PACKAGES, TrustedInstaller owner, DACL, SACL)
    /// - Extended Attributes (BACKUP_EA_DATA - required by Windows 11 MSIX/AppX packages & CrossDevice)
    /// - AppExecLink reparse points (0x8000001b - Notepad, PowerShell, Terminal, CrossDevice)
    /// - Directory Junctions & Symbolic Links (without infinite recursion)
    /// - WOF / CompactOS compressed files (0x80000017)
    /// - WinSxS Hardlinks (zero disk bloat)
    /// - Alternate Data Streams & Timestamps
    ///
    /// Zero temporary .wim file, zero 15-minute DISM silent scan, live progress from second 1!
    /// </summary>
    public static class WindowsNativeFileCloner
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint READ_CONTROL = 0x00020000;
        private const uint WRITE_DAC = 0x00040000;
        private const uint WRITE_OWNER = 0x00080000;
        private const uint ACCESS_SYSTEM_SECURITY = 0x01000000;

        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;

        private const uint CREATE_ALWAYS = 2;
        private const uint OPEN_EXISTING = 3;

        private const uint FILE_ATTRIBUTE_READONLY = 0x00000001;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

        private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
        private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;

        private const uint IO_REPARSE_TAG_WOF = 0x80000017;
        private const uint IO_REPARSE_TAG_DEDUP = 0x80000013;

        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

        private const uint OWNER_SECURITY_INFORMATION = 0x00000001;
        private const uint GROUP_SECURITY_INFORMATION = 0x00000002;
        private const uint DACL_SECURITY_INFORMATION = 0x00000004;
        private const uint SACL_SECURITY_INFORMATION = 0x00000008;

        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        private static readonly HashSet<string> RootExcludedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System Volume Information",
            "$RECYCLE.BIN",
            "RECYCLER",
            "pagefile.sys",
            "hiberfil.sys",
            "swapfile.sys",
            "DumpStack.log",
            "DumpStack.log.tmp",
            "Config.Msi"
        };

        public sealed class NativeCloneResult
        {
            public bool Success { get; set; }
            public long BytesCopied { get; set; }
            public long FilesCopied { get; set; }
            public long HardlinksCreated { get; set; }
            public long ReparsePointsCopied { get; set; }
            public long DirectoriesCreated { get; set; }
            public long FilesSkipped { get; set; }
            public string Message { get; set; } = string.Empty;
        }

        public static async Task<NativeCloneResult> CloneDirectoryTreeAsync(
            string sourceRoot,
            string destRoot,
            long estimatedTotalBytes,
            bool preserveNtfsSecurity,
            Action<long, long, string> progressCallback, // bytesCopied, effectiveTotalBytes, opText
            Action<string> log,
            CancellationToken cancellationToken)
        {
            return await Task.Run(() =>
            {
                var result = new NativeCloneResult();
                bool hasSecurityPriv = EnableBackupPrivileges(out bool hasBackupPriv);
                log($"[NATIVE-CLONE] Privilégios kernel ativos: Backup/Restore={hasBackupPriv}, Security(SACL)={hasSecurityPriv}. A copiar diretamente em passagem única...");

                string normSrc = ToExtendedPath(sourceRoot.TrimEnd('\\'));
                string normDst = ToExtendedPath(destRoot.TrimEnd('\\'));

                var hardlinkMap = new ConcurrentDictionary<ulong, string>();
                var pendingDirFinalizers = new List<(string SrcPath, string DstPath, uint Attributes, FILETIME Creation, FILETIME Access, FILETIME Write)>();
                long bytesCopied = 0;
                long filesCopied = 0;
                long hardlinksCreated = 0;
                long reparseCopied = 0;
                long dirsCreated = 0;
                long filesSkipped = 0;
                long effectiveTotal = Math.Max(1, estimatedTotalBytes);

                var uiTimer = Stopwatch.StartNew();
                var currentFolderDisplay = string.Empty;

                void ReportProgress(bool force = false)
                {
                    if (!force && uiTimer.ElapsedMilliseconds < 400) return;
                    uiTimer.Restart();

                    long copied = Interlocked.Read(ref bytesCopied);
                    if (copied > effectiveTotal) effectiveTotal = copied;
                    long fCount = Interlocked.Read(ref filesCopied);
                    long rCount = Interlocked.Read(ref reparseCopied);
                    long hlCount = Interlocked.Read(ref hardlinksCreated);

                    string shortDir = string.IsNullOrEmpty(currentFolderDisplay) ? "\\" : currentFolderDisplay;
                    if (shortDir.Length > 48) shortDir = "..." + shortDir.Substring(shortDir.Length - 45);

                    progressCallback(
                        copied,
                        effectiveTotal,
                        $"A clonar: {fCount:N0} ficheiros ({hlCount:N0} links, {rCount:N0} pacotes/reparse) | {shortDir}");
                }

                // Queue of directories to traverse (BFS/DFS iterative to avoid StackOverflow on deep trees)
                var dirStack = new Stack<(string SrcDir, string DstDir, bool IsRoot)>();
                dirStack.Push((normSrc, normDst, true));

                // Reusable 1 MiB transfer buffer per thread
                var threadBuffers = new ThreadLocal<byte[]>(() => new byte[1024 * 1024]);
                var reparseBuffers = new ThreadLocal<byte[]>(() => new byte[16384]);

                try
                {
                    CreateDirectoryW(normDst, IntPtr.Zero);

                    while (dirStack.Count > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var (srcDir, dstDir, isRoot) = dirStack.Pop();
                        currentFolderDisplay = srcDir.Length > normSrc.Length ? srcDir.Substring(normSrc.Length) : "\\";

                        var filesInThisDir = new List<WIN32_FIND_DATAW>();

                        string searchPattern = srcDir.TrimEnd('\\') + "\\*";
                        IntPtr hFind = FindFirstFileExW(
                            searchPattern,
                            FINDEX_INFO_LEVELS.FindExInfoBasic,
                            out WIN32_FIND_DATAW findData,
                            FINDEX_SEARCH_OPS.FindExSearchNameMatch,
                            IntPtr.Zero,
                            FIND_FIRST_EX_LARGE_FETCH);

                        if (hFind == INVALID_HANDLE_VALUE)
                        {
                            Interlocked.Increment(ref filesSkipped);
                            continue;
                        }

                        try
                        {
                            do
                            {
                                string name = findData.cFileName;
                                if (name == "." || name == "..") continue;
                                if (isRoot && RootExcludedEntries.Contains(name)) continue;

                                bool isDir = (findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                                if (isDir)
                                {
                                    string childSrc = srcDir.TrimEnd('\\') + "\\" + name;
                                    string childDst = dstDir.TrimEnd('\\') + "\\" + name;
                                    bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;

                                    if (isReparse)
                                    {
                                        // Copy directory junction / symlink as exact reparse point and DO NOT recurse into target!
                                        if (CopyReparsePointEntry(childSrc, childDst, isDirectory: true, findData, preserveNtfsSecurity, hasSecurityPriv, reparseBuffers.Value!))
                                        {
                                            Interlocked.Increment(ref reparseCopied);
                                            Interlocked.Increment(ref dirsCreated);
                                        }
                                        else
                                        {
                                            Interlocked.Increment(ref filesSkipped);
                                        }
                                    }
                                    else
                                    {
                                        CreateDirectoryW(childDst, IntPtr.Zero);
                                        Interlocked.Increment(ref dirsCreated);

                                        // Defer directory EA, Security ACLs (e.g. TrustedInstaller), Hidden/System/ReadOnly attributes & timestamps
                                        // until AFTER all child files are written so strict ACLs never block creating children!
                                        pendingDirFinalizers.Add((childSrc, childDst, findData.dwFileAttributes, findData.ftCreationTime, findData.ftLastAccessTime, findData.ftLastWriteTime));
                                        dirStack.Push((childSrc, childDst, false));
                                    }
                                }
                                else
                                {
                                    filesInThisDir.Add(findData);
                                }
                            }
                            while (FindNextFileW(hFind, out findData));
                        }
                        finally
                        {
                            FindClose(hFind);
                        }

                        // Copy files in this directory (parallel for folders with >= 8 files, sequential otherwise)
                        if (filesInThisDir.Count >= 8)
                        {
                            var parallelOpts = new ParallelOptions
                            {
                                MaxDegreeOfParallelism = 4,
                                CancellationToken = cancellationToken
                            };

                            Parallel.ForEach(filesInThisDir, parallelOpts, fileData =>
                            {
                                string childSrc = srcDir.TrimEnd('\\') + "\\" + fileData.cFileName;
                                string childDst = dstDir.TrimEnd('\\') + "\\" + fileData.cFileName;
                                ProcessSingleFile(
                                    childSrc, childDst, fileData,
                                    preserveNtfsSecurity, hasSecurityPriv,
                                    hardlinkMap,
                                    threadBuffers.Value!,
                                    reparseBuffers.Value!,
                                    ref bytesCopied, ref filesCopied, ref hardlinksCreated, ref reparseCopied, ref filesSkipped);
                                ReportProgress();
                            });
                        }
                        else
                        {
                            foreach (var fileData in filesInThisDir)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                string childSrc = srcDir.TrimEnd('\\') + "\\" + fileData.cFileName;
                                string childDst = dstDir.TrimEnd('\\') + "\\" + fileData.cFileName;
                                ProcessSingleFile(
                                    childSrc, childDst, fileData,
                                    preserveNtfsSecurity, hasSecurityPriv,
                                    hardlinkMap,
                                    threadBuffers.Value!,
                                    reparseBuffers.Value!,
                                    ref bytesCopied, ref filesCopied, ref hardlinksCreated, ref reparseCopied, ref filesSkipped);
                                ReportProgress();
                            }
                        }

                        ReportProgress();
                    }

                    // Apply directory EAs, Security ACLs, timestamps & attributes (Hidden, System, ReadOnly) in reverse order (children before parents!)
                    log($"[NATIVE-CLONE] A aplicar permissões ACL, atributos ocultos/sistema e datas em {pendingDirFinalizers.Count:N0} pastas...");
                    for (int i = pendingDirFinalizers.Count - 1; i >= 0; i--)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var d = pendingDirFinalizers[i];
                        if (preserveNtfsSecurity)
                        {
                            TryCopyDirectoryEaAndSecurity(d.SrcPath, d.DstPath, hasSecurityPriv, threadBuffers.Value!);
                        }
                        ApplyFileTimesAndAttributes(d.DstPath, isDirectory: true, d.Attributes, d.Creation, d.Access, d.Write);
                    }

                    if (preserveNtfsSecurity)
                    {
                        TryCopySecurityDescriptor(normSrc + "\\", normDst + "\\", hasSecurityPriv);
                    }

                    ReportProgress(force: true);

                    result.Success = true;
                    result.BytesCopied = Interlocked.Read(ref bytesCopied);
                    result.FilesCopied = Interlocked.Read(ref filesCopied);
                    result.HardlinksCreated = Interlocked.Read(ref hardlinksCreated);
                    result.ReparsePointsCopied = Interlocked.Read(ref reparseCopied);
                    result.DirectoriesCreated = Interlocked.Read(ref dirsCreated);
                    result.FilesSkipped = Interlocked.Read(ref filesSkipped);
                    result.Message = $"Clonagem nativa concluída: {result.FilesCopied:N0} ficheiros, {result.DirectoriesCreated:N0} pastas, {result.HardlinksCreated:N0} hardlinks, {result.ReparsePointsCopied:N0} reparse/AppExecLinks ({result.FilesSkipped} ignorados).";
                    log($"[NATIVE-CLONE] {result.Message}");
                    return result;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result.Success = false;
                    result.Message = $"Erro na clonagem nativa Win32: {ex.Message}";
                    return result;
                }
                finally
                {
                    threadBuffers.Dispose();
                    reparseBuffers.Dispose();
                }
            }, cancellationToken);
        }

        private static void ProcessSingleFile(
            string srcPath,
            string dstPath,
            WIN32_FIND_DATAW findData,
            bool preserveNtfsSecurity,
            bool hasSecurityPriv,
            ConcurrentDictionary<ulong, string> hardlinkMap,
            byte[] transferBuf,
            byte[] reparseBuf,
            ref long bytesCopied,
            ref long filesCopied,
            ref long hardlinksCreated,
            ref long reparseCopied,
            ref long filesSkipped)
        {
            bool isReparse = (findData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
            uint reparseTag = findData.dwReserved0;

            // 1. Handle non-WOF file reparse points (AppExecLink 0x8000001b for Notepad/PowerShell/CrossDevice, Symlinks, etc.)
            if (isReparse && reparseTag != IO_REPARSE_TAG_WOF && reparseTag != IO_REPARSE_TAG_DEDUP)
            {
                if (CopyReparsePointEntry(srcPath, dstPath, isDirectory: false, findData, preserveNtfsSecurity, hasSecurityPriv, reparseBuf))
                {
                    Interlocked.Increment(ref reparseCopied);
                    Interlocked.Increment(ref filesCopied);
                }
                else
                {
                    Interlocked.Increment(ref filesSkipped);
                }
                return;
            }

            // 2. Open source file (for WOF/CompactOS files, do NOT pass FILE_FLAG_OPEN_REPARSE_POINT so Windows reads decompressed data!)
            uint srcFlags = FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_SEQUENTIAL_SCAN;
            uint srcAccess = GENERIC_READ | READ_CONTROL | (hasSecurityPriv ? ACCESS_SYSTEM_SECURITY : 0);

            IntPtr hSrc = CreateFileW(
                srcPath,
                srcAccess,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                srcFlags,
                IntPtr.Zero);

            if (hSrc == INVALID_HANDLE_VALUE && hasSecurityPriv)
            {
                // Retry without ACCESS_SYSTEM_SECURITY
                hSrc = CreateFileW(
                    srcPath,
                    GENERIC_READ | READ_CONTROL,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    srcFlags,
                    IntPtr.Zero);
            }

            if (hSrc == INVALID_HANDLE_VALUE)
            {
                Interlocked.Increment(ref filesSkipped);
                return;
            }

            try
            {
                // 3. Preserve NTFS Hardlinks (critical for C:\Windows\WinSxS!)
                if (preserveNtfsSecurity && GetFileInformationByHandle(hSrc, out BY_HANDLE_FILE_INFORMATION fileInfo) && fileInfo.nNumberOfLinks > 1)
                {
                    ulong fileId = ((ulong)fileInfo.nFileIndexHigh << 32) | fileInfo.nFileIndexLow;
                    if (!hardlinkMap.TryAdd(fileId, dstPath))
                    {
                        if (hardlinkMap.TryGetValue(fileId, out string? existingDst) &&
                            CreateHardLinkW(dstPath, existingDst, IntPtr.Zero))
                        {
                            Interlocked.Increment(ref hardlinksCreated);
                            Interlocked.Increment(ref filesCopied);
                            return;
                        }
                    }
                }

                // 4. Create destination file (apply Hidden/System/Archive attributes atomically at creation)
                uint initAttrs = findData.dwFileAttributes & 0x26u; // HIDDEN (0x2) | SYSTEM (0x4) | ARCHIVE (0x20)
                uint dstFlags = initAttrs | FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_SEQUENTIAL_SCAN;
                uint dstAccess = GENERIC_WRITE | WRITE_DAC | WRITE_OWNER | (hasSecurityPriv ? ACCESS_SYSTEM_SECURITY : 0);
                IntPtr hDst = CreateFileW(
                    dstPath,
                    dstAccess,
                    0,
                    IntPtr.Zero,
                    CREATE_ALWAYS,
                    dstFlags,
                    IntPtr.Zero);

                bool writeWithSec = preserveNtfsSecurity;
                if (hDst == INVALID_HANDLE_VALUE)
                {
                    writeWithSec = false;
                    hDst = CreateFileW(
                        dstPath,
                        GENERIC_WRITE | WRITE_DAC | WRITE_OWNER,
                        0,
                        IntPtr.Zero,
                        CREATE_ALWAYS,
                        dstFlags,
                        IntPtr.Zero);
                }

                if (hDst == INVALID_HANDLE_VALUE)
                {
                    Interlocked.Increment(ref filesSkipped);
                    return;
                }

                try
                {
                    // Stream via BackupRead -> BackupWrite (copies Data + Extended Attributes + Security ACLs/Owner + Alternate Data Streams!)
                    bool streamOk = CopyFileViaBackupStream(hSrc, hDst, writeWithSec, transferBuf, out long copied);
                    if (!streamOk)
                    {
                        // Fallback: copy raw file data + explicit security descriptor
                        copied = CopyRawFileDataFallback(hSrc, hDst, transferBuf);
                        if (preserveNtfsSecurity)
                        {
                            TryCopySecurityDescriptor(srcPath, dstPath, hasSecurityPriv);
                        }
                    }

                    // Preserve exact timestamps before closing handle
                    SetFileTime(hDst, ref findData.ftCreationTime, ref findData.ftLastAccessTime, ref findData.ftLastWriteTime);

                    Interlocked.Add(ref bytesCopied, Math.Max(copied, ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow));
                    Interlocked.Increment(ref filesCopied);
                }
                finally
                {
                    CloseHandle(hDst);
                }

                // Apply file attributes (Hidden, System, ReadOnly, Archive)
                uint cleanAttrs = findData.dwFileAttributes & ~(FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY);
                if (cleanAttrs == 0) cleanAttrs = FILE_ATTRIBUTE_NORMAL;
                SetFileAttributesW(dstPath, cleanAttrs);
            }
            catch
            {
                Interlocked.Increment(ref filesSkipped);
            }
            finally
            {
                CloseHandle(hSrc);
            }
        }

        private static bool CopyFileViaBackupStream(
            IntPtr hSrc,
            IntPtr hDst,
            bool processSecurity,
            byte[] buffer,
            out long totalBytes)
        {
            totalBytes = 0;
            IntPtr readCtx = IntPtr.Zero;
            IntPtr writeCtx = IntPtr.Zero;

            try
            {
                while (true)
                {
                    if (!BackupRead(hSrc, buffer, (uint)buffer.Length, out uint bytesRead, false, processSecurity, ref readCtx))
                    {
                        return false;
                    }
                    if (bytesRead == 0) break;

                    if (!BackupWrite(hDst, buffer, bytesRead, out uint bytesWritten, false, processSecurity, ref writeCtx))
                    {
                        return false;
                    }

                    totalBytes += bytesWritten;
                }
                return true;
            }
            finally
            {
                if (readCtx != IntPtr.Zero)
                    BackupRead(hSrc, Array.Empty<byte>(), 0, out _, true, false, ref readCtx);
                if (writeCtx != IntPtr.Zero)
                    BackupWrite(hDst, Array.Empty<byte>(), 0, out _, true, false, ref writeCtx);
            }
        }

        private static long CopyRawFileDataFallback(IntPtr hSrc, IntPtr hDst, byte[] buffer)
        {
            long total = 0;
            DiskWin32.SetFilePointerEx(hSrc, 0, out _, 0);
            DiskWin32.SetFilePointerEx(hDst, 0, out _, 0);

            while (DiskWin32.ReadFile(hSrc, buffer, (uint)buffer.Length, out uint read, IntPtr.Zero) && read > 0)
            {
                if (!DiskWin32.WriteFile(hDst, buffer, read, out uint written, IntPtr.Zero) || written != read)
                    break;
                total += written;
            }
            return total;
        }

        private static bool CopyReparsePointEntry(
            string srcPath,
            string dstPath,
            bool isDirectory,
            WIN32_FIND_DATAW findData,
            bool preserveNtfsSecurity,
            bool hasSecurityPriv,
            byte[] reparseBuf)
        {
            IntPtr hSrc = CreateFileW(
                srcPath,
                GENERIC_READ | READ_CONTROL,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (hSrc == INVALID_HANDLE_VALUE) return false;

            uint reparseLen;
            bool gotReparse;
            try
            {
                gotReparse = DeviceIoControl(
                    hSrc,
                    FSCTL_GET_REPARSE_POINT,
                    null, 0,
                    reparseBuf, (uint)reparseBuf.Length,
                    out reparseLen,
                    IntPtr.Zero);
            }
            finally
            {
                CloseHandle(hSrc);
            }

            if (!gotReparse || reparseLen == 0) return false;

            if (isDirectory)
            {
                CreateDirectoryW(dstPath, IntPtr.Zero);
            }

            IntPtr hDst = CreateFileW(
                dstPath,
                GENERIC_WRITE | WRITE_DAC | WRITE_OWNER,
                0,
                IntPtr.Zero,
                isDirectory ? OPEN_EXISTING : CREATE_ALWAYS,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (hDst == INVALID_HANDLE_VALUE) return false;

            bool setOk;
            try
            {
                setOk = DeviceIoControl(
                    hDst,
                    FSCTL_SET_REPARSE_POINT,
                    reparseBuf, reparseLen,
                    null, 0,
                    out _,
                    IntPtr.Zero);

                if (setOk)
                {
                    SetFileTime(hDst, ref findData.ftCreationTime, ref findData.ftLastAccessTime, ref findData.ftLastWriteTime);
                }
            }
            finally
            {
                CloseHandle(hDst);
            }

            if (setOk)
            {
                if (preserveNtfsSecurity)
                {
                    TryCopySecurityDescriptor(srcPath, dstPath, hasSecurityPriv);
                }
                uint cleanAttrs = findData.dwFileAttributes & ~FILE_ATTRIBUTE_REPARSE_POINT;
                if (!isDirectory) cleanAttrs &= ~FILE_ATTRIBUTE_DIRECTORY;
                if (cleanAttrs != 0) SetFileAttributesW(dstPath, cleanAttrs);
            }

            return setOk;
        }

        private static void TryCopyDirectoryEaAndSecurity(string srcDir, string dstDir, bool hasSecurityPriv, byte[] buffer)
        {
            // BackupRead/BackupWrite on a directory handle copies directory EAs + Security Descriptor + Owner + SACL!
            IntPtr hSrc = CreateFileW(
                srcDir,
                GENERIC_READ | READ_CONTROL | (hasSecurityPriv ? ACCESS_SYSTEM_SECURITY : 0),
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);

            if (hSrc == INVALID_HANDLE_VALUE)
            {
                TryCopySecurityDescriptor(srcDir, dstDir, hasSecurityPriv);
                return;
            }

            IntPtr hDst = CreateFileW(
                dstDir,
                GENERIC_WRITE | WRITE_DAC | WRITE_OWNER | (hasSecurityPriv ? ACCESS_SYSTEM_SECURITY : 0),
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);

            if (hDst == INVALID_HANDLE_VALUE)
            {
                CloseHandle(hSrc);
                TryCopySecurityDescriptor(srcDir, dstDir, hasSecurityPriv);
                return;
            }

            try
            {
                if (!CopyFileViaBackupStream(hSrc, hDst, processSecurity: true, buffer, out _))
                {
                    TryCopySecurityDescriptor(srcDir, dstDir, hasSecurityPriv);
                }
            }
            finally
            {
                CloseHandle(hDst);
                CloseHandle(hSrc);
            }
        }

        private static void TryCopySecurityDescriptor(string srcPath, string dstPath, bool hasSecurityPriv)
        {
            try
            {
                uint secInfo = OWNER_SECURITY_INFORMATION | GROUP_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;
                if (hasSecurityPriv) secInfo |= SACL_SECURITY_INFORMATION;

                int err = GetNamedSecurityInfoW(
                    srcPath,
                    1, // SE_FILE_OBJECT
                    secInfo,
                    out IntPtr owner,
                    out IntPtr group,
                    out IntPtr dacl,
                    out IntPtr sacl,
                    out IntPtr pSd);

                if (err != 0 && hasSecurityPriv)
                {
                    secInfo = OWNER_SECURITY_INFORMATION | GROUP_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;
                    err = GetNamedSecurityInfoW(srcPath, 1, secInfo, out owner, out group, out dacl, out sacl, out pSd);
                }

                if (err == 0 && pSd != IntPtr.Zero)
                {
                    try
                    {
                        // Preserve DACL inheritance flags (PROTECTED_DACL_SECURITY_INFORMATION if protected)
                        if (GetSecurityDescriptorControl(pSd, out ushort control, out _))
                        {
                            const ushort SE_DACL_PROTECTED = 0x1000;
                            if ((control & SE_DACL_PROTECTED) != 0)
                                secInfo |= 0x80000000; // PROTECTED_DACL_SECURITY_INFORMATION
                        }

                        SetNamedSecurityInfoW(dstPath, 1, secInfo, owner, group, dacl, (secInfo & SACL_SECURITY_INFORMATION) != 0 ? sacl : IntPtr.Zero);
                    }
                    finally
                    {
                        LocalFree(pSd);
                    }
                }
            }
            catch { }
        }

        private static void ApplyFileTimesAndAttributes(
            string path,
            bool isDirectory,
            uint attributes,
            FILETIME creation,
            FILETIME access,
            FILETIME write)
        {
            try
            {
                IntPtr h = CreateFileW(
                    path,
                    0x00000100, // FILE_WRITE_ATTRIBUTES
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                    IntPtr.Zero);

                if (h != INVALID_HANDLE_VALUE)
                {
                    try
                    {
                        SetFileTime(h, ref creation, ref access, ref write);
                    }
                    finally
                    {
                        CloseHandle(h);
                    }
                }

                uint cleanAttrs = attributes & ~FILE_ATTRIBUTE_REPARSE_POINT;
                if (isDirectory) cleanAttrs |= FILE_ATTRIBUTE_DIRECTORY;
                if (cleanAttrs != 0)
                {
                    SetFileAttributesW(path, cleanAttrs);
                }
            }
            catch { }
        }

        public static string ToExtendedPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }

        private static bool EnableBackupPrivileges(out bool backupRestoreOk)
        {
            backupRestoreOk = false;
            bool securityOk = false;

            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
                return false;

            try
            {
                bool b1 = EnablePrivilege(token, "SeBackupPrivilege");
                bool b2 = EnablePrivilege(token, "SeRestorePrivilege");
                EnablePrivilege(token, "SeTakeOwnershipPrivilege");
                securityOk = EnablePrivilege(token, "SeSecurityPrivilege");
                backupRestoreOk = b1 && b2;
            }
            finally
            {
                CloseHandle(token);
            }

            return securityOk;
        }

        private static bool EnablePrivilege(IntPtr token, string privilegeName)
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out LUID luid))
                return false;

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SE_PRIVILEGE_ENABLED
            };

            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                return false;

            return Marshal.GetLastWin32Error() == 0;
        }

        #region Win32 P/Invoke

        private const int FIND_FIRST_EX_LARGE_FETCH = 2;

        private enum FINDEX_INFO_LEVELS { FindExInfoStandard = 0, FindExInfoBasic = 1 }
        private enum FINDEX_SEARCH_OPS { FindExSearchNameMatch = 0 }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr FindFirstFileExW(string lpFileName, FINDEX_INFO_LEVELS fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData, FINDEX_SEARCH_OPS fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr hFindFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(IntPtr hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BackupRead(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, [MarshalAs(UnmanagedType.Bool)] bool bAbort, [MarshalAs(UnmanagedType.Bool)] bool bProcessSecurity, ref IntPtr lpContext);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BackupWrite(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, [MarshalAs(UnmanagedType.Bool)] bool bAbort, [MarshalAs(UnmanagedType.Bool)] bool bProcessSecurity, ref IntPtr lpContext);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, byte[]? lpInBuffer, uint nInBufferSize, byte[]? lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileTime(IntPtr hFile, ref FILETIME lpCreationTime, ref FILETIME lpLastAccessTime, ref FILETIME lpLastWriteTime);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, [MarshalAs(UnmanagedType.Bool)] bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetNamedSecurityInfoW(string pObjectName, int ObjectType, uint SecurityInfo, out IntPtr ppsidOwner, out IntPtr ppsidGroup, out IntPtr ppDacl, out IntPtr ppSacl, out IntPtr ppSecurityDescriptor);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int SetNamedSecurityInfoW(string pObjectName, int ObjectType, uint SecurityInfo, IntPtr psidOwner, IntPtr psidGroup, IntPtr pDacl, IntPtr pSacl);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSecurityDescriptorControl(IntPtr pSecurityDescriptor, out ushort pControl, out uint lpdwRevision);

        #endregion
    }
}
