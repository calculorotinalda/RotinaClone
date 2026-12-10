using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using RotinaClone.Domain.Models;
using RotinaClone.Infrastructure.Native;

namespace RotinaClone.Application.Cloning
{
    public static class DiskBootAndResizeHelper
    {
        /// <summary>
        /// Gets the exact physical size in bytes of a disk via WMI Win32_DiskDrive.
        /// </summary>
        public static long GetPhysicalDiskSizeBytes(int diskIndex)
        {
            if (diskIndex < 0) return 0;

            try
            {
                using (var searcher = new ManagementObjectSearcher($"SELECT Size FROM Win32_DiskDrive WHERE Index = {diskIndex}"))
                using (var collection = searcher.Get())
                {
                    foreach (ManagementObject drive in collection)
                    {
                        if (drive["Size"] != null)
                        {
                            long size = Convert.ToInt64(drive["Size"]);
                            if (size > 0) return size;
                        }
                    }
                }
            }
            catch
            {
                // Ignore WMI query failure
            }

            return 0;
        }

        /// <summary>
        /// Returns true if the physical disk is detected as SSD or NVMe; false for mechanical HDD / unknown.
        /// Used to adapt worker concurrency (HDDs perform 2-3x faster with 2 sequential workers vs 8 random-seeking workers).
        /// </summary>
        public static bool IsSolidStateDisk(int diskIndex)
        {
            if (diskIndex < 0) return false;
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    @"root\Microsoft\Windows\Storage",
                    $"SELECT MediaType, BusType FROM MSFT_PhysicalDisk WHERE DeviceId = '{diskIndex}'");
                using var collection = searcher.Get();
                foreach (ManagementObject drive in collection)
                {
                    ushort mediaType = drive["MediaType"] != null ? Convert.ToUInt16(drive["MediaType"]) : (ushort)0;
                    ushort busType = drive["BusType"] != null ? Convert.ToUInt16(drive["BusType"]) : (ushort)0;
                    if (mediaType == 4 || busType == 17) return true; // 4 = SSD, 17 = NVMe
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Returns available unused drive letters (excluding A, B, C, and X which is reserved for WinPE)
        /// for temporary diskpart or VSS assignments.
        /// </summary>
        public static List<string> AllocateFreeDriveLetters(int count)
        {
            var used = new HashSet<char> { 'A', 'B', 'C', 'X' };
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (!string.IsNullOrEmpty(drive.Name))
                    {
                        used.Add(char.ToUpperInvariant(drive.Name[0]));
                    }
                }
                foreach (var logical in Environment.GetLogicalDrives())
                {
                    if (!string.IsNullOrEmpty(logical))
                    {
                        used.Add(char.ToUpperInvariant(logical[0]));
                    }
                }
            }
            catch
            {
                // Best effort
            }

            var result = new List<string>();
            for (char c = 'Z'; c >= 'D' && result.Count < count; c--)
            {
                if (!used.Contains(c))
                {
                    result.Add(c.ToString());
                    used.Add(c);
                }
            }

            return result;
        }

        /// <summary>
        /// Configures Windows bootloader on the destination disk according to resolved BootMode (UEFI or CSM).
        /// </summary>
        public static async Task<bool> ConfigureWindowsBootAsync(
            string osDriveLetter,
            string bootPartitionLetter,
            BootMode resolvedBootMode,
            Action<string> log)
        {
            string osRoot = osDriveLetter.TrimEnd('\\', ':');
            string bootRoot = bootPartitionLetter.TrimEnd('\\', ':');
            string windowsDir = $"{osRoot}:\\Windows";

            if (!Directory.Exists(windowsDir))
            {
                log($"[INFO] Pasta {windowsDir} não encontrada; disco tratado como disco de dados (sem configuração de arranque).");
                return true;
            }

            // Wait briefly for the boot/EFI partition to be mounted before running bcdboot
            for (int w = 0; w < 6; w++)
            {
                if (Directory.Exists($"{bootRoot}:\\")) break;
                await Task.Delay(500);
            }

            string firmwareArg = resolvedBootMode == BootMode.Uefi ? "UEFI" : "BIOS";
            string bcdbootArgs = $"\"{windowsDir}\" /s {bootRoot}: /f {firmwareArg}";
            log($"[BOOT] A configurar arranque Windows em modo {BootEnvironmentHelper.GetBootModeDisplayName(resolvedBootMode)}: bcdboot {bcdbootArgs}");

            var bcdResult = await PowerShellRunner.RunCommandAsync("bcdboot.exe", bcdbootArgs, 60000);
            if (!string.IsNullOrWhiteSpace(bcdResult.Output))
            {
                log($"[BOOT] {bcdResult.Output.Trim()}");
            }

            if (bcdResult.ExitCode != 0)
            {
                log($"[ERROR] Falha ao configurar bootloader com bcdboot (código {bcdResult.ExitCode}): {bcdResult.Error}");
                return false;
            }

            // For CSM / Legacy BIOS, also ensure MBR boot sector code is written cleanly
            if (resolvedBootMode == BootMode.Csm)
            {
                string bootsectPath = Path.Combine(Environment.SystemDirectory, "bootsect.exe");
                if (File.Exists(bootsectPath))
                {
                    log($"[BOOT] A gravar código de arranque MBR (CSM) em {bootRoot}: via bootsect /nt60 {bootRoot}: /mbr /force");
                    var bsResult = await PowerShellRunner.RunCommandAsync(bootsectPath, $"/nt60 {bootRoot}: /mbr /force", 30000);
                    if (bsResult.ExitCode != 0)
                    {
                        log($"[WARNING] bootsect terminou com código {bsResult.ExitCode}: {bsResult.Error}");
                    }
                    else
                    {
                        log("[BOOT] Setor de arranque MBR (CSM) gravado com sucesso.");
                    }
                }
                else
                {
                    log("[INFO] bootsect.exe não disponível neste ambiente; bcdboot /f BIOS já configurou o arranque CSM.");
                }
            }

            // Hide the temporary boot/EFI partition letter so Windows does not display it in Explorer
            await RemoveDriveLetterAsync(bootRoot, log);
            log($"[BOOT] Configuração de arranque {firmwareArg} concluída com sucesso!");
            return true;
        }

        public static async Task RemoveDriveLetterAsync(string letter, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(letter)) return;
            string cleanLetter = letter.TrimEnd('\\', ':');

            string scriptPath = Path.Combine(Path.GetTempPath(), $"rotinaclone_remletter_{Guid.NewGuid():N}.txt");
            try
            {
                File.WriteAllText(scriptPath, $"select volume {cleanLetter}\r\nremove letter={cleanLetter}\r\n");
                var res = await PowerShellRunner.RunCommandAsync("diskpart.exe", $"/s \"{scriptPath}\"", 20000);
                if (res.ExitCode == 0)
                {
                    log($"[INFO] Letra temporária {cleanLetter}: removida da partição de arranque.");
                }
            }
            catch (Exception ex)
            {
                log($"[WARNING] Não foi possível remover letra temporária {cleanLetter}:: {ex.Message}");
            }
            finally
            {
                try { File.Delete(scriptPath); } catch { }
            }
        }

        /// <summary>
        /// After a sector-by-sector clone to a larger disk (e.g. 512GB -> 1TB), repairs the GPT backup header
        /// and automatically extends the expandable NTFS OS/data partition to use the full disk capacity.
        /// </summary>
        public static async Task<bool> ExpandDestinationPartitionsAsync(
            int destinationDiskIndex,
            BootMode resolvedBootMode,
            Action<string> log)
        {
            log($"[RESIZE] A atualizar geometria e cabeçalho de partições ({resolvedBootMode}) no Disco {destinationDiskIndex}...");

            // PowerShell script updates disk metadata (relocates secondary GPT header on larger disks)
            // and expands the largest expandable NTFS partition to SizeMax.
            string psScript = $@"
$ErrorActionPreference = 'Stop'
Update-Disk -Number {destinationDiskIndex} -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
$parts = Get-Partition -DiskNumber {destinationDiskIndex} | Sort-Object Offset -Descending
$expanded = $false
foreach ($p in $parts) {{
    try {{
        $vol = Get-Volume -Partition $p -ErrorAction SilentlyContinue
        if ($vol -and ($vol.FileSystem -eq 'NTFS' -or $vol.FileSystem -eq 'ReFS')) {{
            $supported = Get-PartitionSupportedSize -DiskNumber {destinationDiskIndex} -PartitionNumber $p.PartitionNumber
            if ($supported.SizeMax -gt ($p.Size + 10MB)) {{
                Resize-Partition -DiskNumber {destinationDiskIndex} -PartitionNumber $p.PartitionNumber -Size $supported.SizeMax
                Write-Output ""EXPANDED:Partition=$($p.PartitionNumber);OldGB=$([math]::Round($p.Size/1GB,2));NewGB=$([math]::Round($supported.SizeMax/1GB,2))""
                $expanded = $true
                break
            }}
        }}
    }} catch {{
        Write-Output ""SKIP:Partition=$($p.PartitionNumber);Reason=$($_.Exception.Message)""
    }}
}}
if (-not $expanded) {{
    Write-Output 'NO_DIRECT_EXPAND'
}}
";

            var psResult = await PowerShellRunner.RunPowerShellScriptAsync(psScript, 60000);
            if (!string.IsNullOrWhiteSpace(psResult.Output))
            {
                foreach (var line in psResult.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    log($"[RESIZE] {line.Trim()}");
                }
            }

            if (psResult.ExitCode == 0 && psResult.Output.Contains("EXPANDED:", StringComparison.OrdinalIgnoreCase))
            {
                log("[RESIZE] Partição redimensionada automaticamente para o tamanho total do disco de destino!");
                return true;
            }

            // Fallback: try diskpart rescan + extend on last partition
            log("[RESIZE] A tentar extensão alternativa via diskpart...");
            string scriptPath = Path.Combine(Path.GetTempPath(), $"rotinaclone_extend_{Guid.NewGuid():N}.txt");
            try
            {
                // Find the highest partition index via WMI
                int lastPartIndex = -1;
                using (var searcher = new ManagementObjectSearcher($"SELECT Index, StartingOffset FROM Win32_DiskPartition WHERE DiskIndex = {destinationDiskIndex}"))
                using (var col = searcher.Get())
                {
                    long maxOffset = -1;
                    foreach (ManagementObject p in col)
                    {
                        long off = Convert.ToInt64(p["StartingOffset"]);
                        if (off > maxOffset)
                        {
                            maxOffset = off;
                            lastPartIndex = Convert.ToInt32(p["Index"]) + 1; // diskpart is 1-based
                        }
                    }
                }

                if (lastPartIndex > 0)
                {
                    File.WriteAllText(scriptPath, $"rescan\r\nselect disk {destinationDiskIndex}\r\nselect partition {lastPartIndex}\r\nextend\r\n");
                    var dpResult = await PowerShellRunner.RunCommandAsync("diskpart.exe", $"/s \"{scriptPath}\"", 45000);
                    if (dpResult.ExitCode == 0)
                    {
                        log("[RESIZE] Partição estendida com sucesso via diskpart!");
                        return true;
                    }
                    log($"[WARNING] diskpart extend retornou código {dpResult.ExitCode}: {dpResult.Output.Trim()}");
                }
            }
            catch (Exception ex)
            {
                log($"[WARNING] Falha no redimensionamento pós-clone: {ex.Message}");
            }
            finally
            {
                try { File.Delete(scriptPath); } catch { }
            }

            return false;
        }
    }
}
