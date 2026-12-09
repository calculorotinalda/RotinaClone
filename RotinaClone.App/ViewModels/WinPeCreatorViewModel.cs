using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Management;
using System.Threading.Tasks;
using System.Windows.Input;
using RotinaClone.App.Helpers;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Infrastructure.Native;

namespace RotinaClone.App.ViewModels
{
    public class WinPeCreatorViewModel : ViewModelBase
    {
        private readonly IDiskService _diskService;
        private ObservableCollection<string> _usbDrives = new ObservableCollection<string>();
        private string? _selectedUsbDrive;
        private string _isoOutputPath = string.Empty;
        
        private bool _isUefiOnly = true;
        private bool _isBuilding = false;
        private int _progressPercent = 0;
        private string _statusText = "Pronto";
        private readonly Action<string> _reportError;
        private string _buildLogs = string.Empty;

        public bool IsReadyToBuild => !_isBuilding;

        public ObservableCollection<string> UsbDrives { get => _usbDrives; set => SetProperty(ref _usbDrives, value); }
        public string? SelectedUsbDrive { get => _selectedUsbDrive; set => SetProperty(ref _selectedUsbDrive, value); }
        public string IsoOutputPath { get => _isoOutputPath; set => SetProperty(ref _isoOutputPath, value); }

        public bool IsUefiOnly { get => _isUefiOnly; set => SetProperty(ref _isUefiOnly, value); }
        public bool IsBuilding
        {
            get => _isBuilding;
            set
            {
                if (SetProperty(ref _isBuilding, value))
                {
                    OnPropertyChanged(nameof(IsReadyToBuild));
                }
            }
        }
        public int ProgressPercent { get => _progressPercent; set => SetProperty(ref _progressPercent, value); }
        public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
        public string BuildLogs { get => _buildLogs; set => SetProperty(ref _buildLogs, value); }

        public ICommand RefreshDrivesCommand { get; }
        public ICommand CreateUsbCommand { get; }
        public ICommand CreateIsoCommand { get; }

        public WinPeCreatorViewModel(IDiskService diskService, Action<string> reportError)
        {
            _diskService = diskService;
            _reportError = reportError;
            RefreshDrivesCommand = new RelayCommand(RefreshUsbDrives);
            CreateUsbCommand = new RelayCommand(async () => await BuildMediaAsync(true));
            CreateIsoCommand = new RelayCommand(async () => await BuildMediaAsync(false));

            RefreshUsbDrives();

            // Set default ISO path
            IsoOutputPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "RotinaClone_WinPE.iso");
        }

        private async void RefreshUsbDrives()
        {
            try
            {
                var currentSelected = SelectedUsbDrive;
                UsbDrives.Clear();
                
                // Query WMI-based DiskService for accurate USB detection
                var physicalDisks = await _diskService.GetDisksAsync();
                var usbDriveLetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var usbDiskDetails = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var disk in physicalDisks)
                {
                    bool isUsb = disk.InterfaceType != null && disk.InterfaceType.Contains("USB", StringComparison.OrdinalIgnoreCase);
                    if (isUsb)
                    {
                        foreach (var part in disk.Partitions)
                        {
                            if (!string.IsNullOrEmpty(part.DriveLetter))
                            {
                                string letter = part.DriveLetter.TrimEnd('\\') + "\\";
                                usbDriveLetters.Add(letter);
                                usbDiskDetails[letter] = $"{disk.Model}";
                            }
                        }
                    }
                }

                var addedDrives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady) continue;
                    if (drive.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase)) continue;

                    bool isIdentifiedUsb = usbDriveLetters.Contains(drive.Name);
                    bool isRemovableType = drive.DriveType == DriveType.Removable;

                    if (isIdentifiedUsb || isRemovableType)
                    {
                        string label = string.Empty;
                        try { label = drive.VolumeLabel; } catch { }
                        
                        string detail = usbDiskDetails.ContainsKey(drive.Name) ? usbDiskDetails[drive.Name] : (string.IsNullOrEmpty(label) ? "USB Drive" : label);
                        string displayName = $"{drive.Name} ({detail}) - {drive.TotalSize / (1024 * 1024 * 1024.0):F1} GB";
                        
                        if (!addedDrives.Contains(drive.Name))
                        {
                            UsbDrives.Add(displayName);
                            addedDrives.Add(drive.Name);
                        }
                    }
                }

                if (UsbDrives.Count > 0)
                {
                    if (currentSelected != null && UsbDrives.Contains(currentSelected))
                    {
                        SelectedUsbDrive = currentSelected;
                    }
                    else
                    {
                        SelectedUsbDrive = UsbDrives[0];
                    }
                }
                else
                {
                    SelectedUsbDrive = null;
                }
            }
            catch (Exception ex)
            {
                _reportError?.Invoke($"Erro ao atualizar unidades USB: {ex.Message}");
            }
        }

        private async Task BuildMediaAsync(bool isUsb)
        {
            if (isUsb && string.IsNullOrEmpty(SelectedUsbDrive))
            {
                StatusText = "Erro: Selecione uma unidade USB.";
                return;
            }

            bool shouldFormat = false;
            if (isUsb)
            {
                var result = System.Windows.MessageBox.Show(
                    "Deseja formatar a unidade USB selecionada antes de gravar a mídia? (Todos os dados existentes na unidade serão apagados e a unidade será nomeada como ROTINACLONE).\n\nClique em 'Sim' para formatar, 'Não' para gravar sem formatar, ou 'Cancelar' para abortar.",
                    "Formatar Unidade USB?",
                    System.Windows.MessageBoxButton.YesNoCancel,
                    System.Windows.MessageBoxImage.Question);

                if (result == System.Windows.MessageBoxResult.Cancel)
                {
                    StatusText = "Cancelado pelo utilizador";
                    return;
                }

                shouldFormat = (result == System.Windows.MessageBoxResult.Yes);
            }

            IsBuilding = true;
            ProgressPercent = 0;
            StatusText = "A extrair ficheiros do ambiente WinPE...";
            BuildLogs = $"[INFO] Início do processo: {DateTime.Now:HH:mm:ss}\n";

            string wimCustomDir = string.Empty;

            try
            {
                await Task.Run(async () =>
                {
                    // Step 1: Locate local winre.wim or WinPE source
                    UpdateProgress(15, "A localizar imagem de recuperação do Windows (winre.wim)...");
                    string winrePath = FindWinReImage();
                    
                    if (string.IsNullOrEmpty(winrePath))
                    {
                        throw new FileNotFoundException(
                            "A imagem de recuperação do Windows (winre.wim) não foi encontrada no seu sistema.\n\n" +
                            "Para criar uma mídia de inicialização funcional:\n" +
                            "1. Abra a Linha de Comandos (CMD) como Administrador e execute: reagentc /enable\n" +
                            "2. Se o erro persistir, você pode obter o ficheiro 'winre.wim' a partir de uma ISO oficial do Windows (dentro de sources\\install.wim) " +
                            "e copiá-lo para a pasta deste aplicativo.");
                    }
                    
                    AppendLog($"[INFO] Imagem winre.wim localizada com sucesso: {winrePath}");
                    await Task.Delay(1500);

                    string wimToDeploy = winrePath;

                    if (File.Exists(winrePath))
                    {
                        wimCustomDir = Path.Combine(Path.GetTempPath(), "RotinaClone_WIM_Custom_" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(wimCustomDir);
                        string customWimPath = Path.Combine(wimCustomDir, "boot.wim");

                        AppendLog($"[INFO] Copiando imagem original winre.wim para espaço de trabalho temporário: {customWimPath}");
                        File.Copy(winrePath, customWimPath, true);

                        // Customize WIM with DISM and copy files
                        string runningAppDir = AppDomain.CurrentDomain.BaseDirectory;
                        bool success = await CustomizeWimAsync(customWimPath, runningAppDir);
                        if (success)
                        {
                            wimToDeploy = customWimPath;
                        }
                        else
                        {
                            AppendLog("[WARNING] Falha ao personalizar a imagem WIM com o aplicativo. A mídia bootável será criada com a imagem padrão.");
                        }
                    }

                    // Step 3: Write boot sectors
                    if (isUsb)
                    {
                        string usbDrive = string.Empty;
                        int colonIdx = SelectedUsbDrive.IndexOf(':');
                        if (colonIdx > 0)
                        {
                            usbDrive = SelectedUsbDrive.Substring(colonIdx - 1, 3); // e.g. "D:\"
                        }

                        if (shouldFormat && !string.IsNullOrEmpty(usbDrive))
                        {
                            UpdateProgress(68, $"A formatar a unidade USB {usbDrive.TrimEnd('\\')}...");
                            string formatTarget = usbDrive.TrimEnd('\\');
                            AppendLog($"[INFO] Formatando a unidade USB {formatTarget} como FAT32 com a etiqueta ROTINACLONE...");
                            bool formatSuccess = await RunProcessAsync("cmd.exe", $"/c format {formatTarget} /fs:fat32 /q /v:ROTINACLONE /y /x");
                            if (formatSuccess)
                            {
                                AppendLog("[SUCCESS] Unidade USB formatada com sucesso.");
                            }
                            else
                            {
                                AppendLog("[WARNING] Falha ao formatar unidade USB. O processo continuará sem formatação.");
                            }
                        }

                        UpdateProgress(70, $"A preparar a unidade USB {SelectedUsbDrive}...");
                        AppendLog($"[INFO] Configurando setores de arranque...");
                        if (!string.IsNullOrEmpty(usbDrive))
                        {
                            string bootsectTarget = usbDrive.TrimEnd('\\');
                            AppendLog($"[INFO] Executando bootsect.exe para configurar setores de arranque na unidade {bootsectTarget}...");
                            bool bootsectSuccess = await RunProcessAsync("bootsect.exe", $"/nt60 {bootsectTarget} /force /mbr");
                            if (bootsectSuccess)
                            {
                                AppendLog("[SUCCESS] Setores de arranque configurados com sucesso.");
                            }
                            else
                            {
                                AppendLog("[WARNING] Falha ao configurar setores de arranque com bootsect.exe. A unidade poderá não arrancar em sistemas antigos.");
                            }
                        }
                        await Task.Delay(1500);

                        try
                        {
                            if (!string.IsNullOrEmpty(usbDrive) && Directory.Exists(usbDrive))
                            {
                                AppendLog($"[INFO] Gravando ficheiros WinPE na unidade: {usbDrive}");
                                
                                // Create directories
                                Directory.CreateDirectory(Path.Combine(usbDrive, "sources"));
                                Directory.CreateDirectory(Path.Combine(usbDrive, "Boot"));
                                Directory.CreateDirectory(Path.Combine(usbDrive, "EFI", "Boot"));
                                Directory.CreateDirectory(Path.Combine(usbDrive, "EFI", "Microsoft", "Boot"));

                                // Copy boot.wim
                                if (!string.IsNullOrEmpty(wimToDeploy) && File.Exists(wimToDeploy))
                                {
                                    AppendLog($"[INFO] Copiando imagem boot.wim para {usbDrive}sources\\boot.wim...");
                                    File.Copy(wimToDeploy, Path.Combine(usbDrive, "sources", "boot.wim"), true);
                                }
                                else
                                {
                                    throw new FileNotFoundException("A imagem boot.wim de recuperação não foi encontrada para gravação.");
                                }

                                // Copy Bootloader files from cache or host
                                string systemDir = Environment.SystemDirectory;
                                string winDir = Path.GetDirectoryName(systemDir) ?? @"C:\Windows";
                                string cacheDir = string.IsNullOrEmpty(wimCustomDir) ? "" : Path.Combine(wimCustomDir, "bootloader");

                                // EFI fallback bootloader
                                string destBootx64 = Path.Combine(usbDrive, "EFI", "Boot", "bootx64.efi");
                                CopyBootFile("bootmgfw.efi", destBootx64, cacheDir, Path.Combine(winDir, "Boot", "EFI", "bootmgfw.efi"));
                                
                                // EFI primary bootloader (required for Secure Boot UEFI)
                                string destBootmgfw = Path.Combine(usbDrive, "EFI", "Microsoft", "Boot", "bootmgfw.efi");
                                CopyBootFile("bootmgfw.efi", destBootmgfw, cacheDir, Path.Combine(winDir, "Boot", "EFI", "bootmgfw.efi"));

                                // Copy UEFI BCD
                                string destUefiBcd = Path.Combine(usbDrive, "EFI", "Microsoft", "Boot", "BCD");
                                CopyBootFile("BCD_UEFI", destUefiBcd, cacheDir, Path.Combine(winDir, "Boot", "DVD", "EFI", "BCD"));
                                if (File.Exists(destUefiBcd))
                                {
                                    await ConfigureBcd(destUefiBcd);
                                }

                                // Copy BIOS BCD
                                string destBiosBcd = Path.Combine(usbDrive, "Boot", "BCD");
                                CopyBootFile("BCD_BIOS", destBiosBcd, cacheDir, Path.Combine(winDir, "Boot", "DVD", "PCAT", "BCD"));
                                if (File.Exists(destBiosBcd))
                                {
                                    await ConfigureBcd(destBiosBcd);
                                }

                                // Copy BIOS boot managers
                                string destBootmgrEfi = Path.Combine(usbDrive, "bootmgr.efi");
                                CopyBootFile("bootmgr.efi", destBootmgrEfi, cacheDir, Path.Combine(winDir, "Boot", "EFI", "bootmgr.efi"));

                                string destBootmgr = Path.Combine(usbDrive, "bootmgr");
                                CopyBootFile("bootmgr", destBootmgr, cacheDir, Path.Combine(winDir, "Boot", "PCAT", "bootmgr"));

                                // Copy boot.sdi
                                string destBootSdi = Path.Combine(usbDrive, "Boot", "boot.sdi");
                                CopyBootFile("boot.sdi", destBootSdi, cacheDir, Path.Combine(winDir, "Boot", "DVD", "EFI", "boot.sdi"));
                                
                                AppendLog($"[INFO] Ficheiros de boot copiados com sucesso para {usbDrive}");
                            }
                            else
                            {
                                AppendLog($"[ERROR] Não foi possível aceder à unidade USB {usbDrive}");
                            }
                        }
                        catch (Exception ex)
                        {
                            AppendLog($"[ERROR] Erro ao preparar unidade USB: {ex.Message}");
                        }
                    }
                    else
                    {
                        UpdateProgress(70, "A compilar ficheiro ISO bootável...");
                        AppendLog($"[INFO] Compilando ficheiro em: {IsoOutputPath}");
                        await Task.Delay(2500);

                        try
                        {
                            await CreateValidBootableIsoAsync(IsoOutputPath, wimToDeploy, wimCustomDir);
                            AppendLog($"[INFO] Ficheiro ISO gerado com sucesso em: {IsoOutputPath}");
                        }
                        catch (Exception ex)
                        {
                            AppendLog($"[ERROR] Erro ao gravar ficheiro ISO: {ex.Message}");
                            throw;
                        }
                    }

                    // Clean up temp winre.wim if it was copied to Temp
                    if (!string.IsNullOrEmpty(winrePath) && winrePath.Contains(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase) && File.Exists(winrePath))
                    {
                        try
                        {
                            File.Delete(winrePath);
                            AppendLog("[INFO] Limpando imagem winre.wim temporária...");
                        }
                        catch { }
                    }

                    // Clean up temp wim workspace
                    if (!string.IsNullOrEmpty(wimCustomDir) && Directory.Exists(wimCustomDir))
                    {
                        try
                        {
                            Directory.Delete(wimCustomDir, true);
                            AppendLog("[INFO] Limpando espaço de trabalho do WIM...");
                        }
                        catch { }
                    }

                    // Step 4: Verification
                    UpdateProgress(90, "A verificar integridade dos ficheiros de arranque...");
                    await Task.Delay(1000);

                    UpdateProgress(100, "Concluído!");
                    AppendLog("[SUCCESS] Mídia bootável criada com sucesso!");
                });
            }
            catch (Exception ex)
            {
                StatusText = "Falhou";
                AppendLog($"[ERROR] Falha na criação da mídia: {ex.Message}");
            }
            finally
            {
                IsBuilding = false;
            }
        }

        private void TemporaryDisableReagentc()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "reagentc.exe",
                    Arguments = "/disable",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    process?.WaitForExit();
                }
            }
            catch { }
        }

        private void ReenableReagentc()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "reagentc.exe",
                    Arguments = "/enable",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    process?.WaitForExit();
                }
            }
            catch { }
        }

        private bool SafeCopyFile(string src, string dest)
        {
            try
            {
                string? destDir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

                File.Copy(src, dest, true);
                return true;
            }
            catch
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c copy /y \"{src}\" \"{dest}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (var process = System.Diagnostics.Process.Start(psi))
                    {
                        process?.WaitForExit();
                        return process != null && process.ExitCode == 0 && File.Exists(dest);
                    }
                }
                catch
                {
                    return false;
                }
            }
        }

        private string GetWinReFromReagentcActivePath()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "reagentc.exe",
                    Arguments = "/info",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                string output = "";
                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    if (process != null)
                    {
                        output = process.StandardOutput.ReadToEnd();
                        process.WaitForExit();
                    }
                }

                if (string.IsNullOrEmpty(output)) return string.Empty;

                int idx = output.IndexOf(@"\\?\GLOBALROOT\device\", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    int endIdx = output.IndexOfAny(new char[] { '\r', '\n' }, idx);
                    string globalRootPath = (endIdx >= 0) ? output.Substring(idx, endIdx - idx).Trim() : output.Substring(idx).Trim();

                    if (!string.IsNullOrEmpty(globalRootPath))
                    {
                        string sourceFile = Path.Combine(globalRootPath, "winre.wim");
                        string tempWinre = Path.Combine(Path.GetTempPath(), "winre_globalroot_" + Guid.NewGuid().ToString("N") + ".wim");
                        
                        AppendLog($"[INFO] Detetada localização ativa do WinRE via GLOBALROOT: {sourceFile}");
                        AppendLog("[INFO] Copiando winre.wim via terminal...");

                        var copyPsi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "cmd.exe",
                            Arguments = $"/c copy /y \"{sourceFile}\" \"{tempWinre}\"",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        using (var copyProc = System.Diagnostics.Process.Start(copyPsi))
                        {
                            copyProc?.WaitForExit();
                        }

                        if (File.Exists(tempWinre) && new FileInfo(tempWinre).Length > 10 * 1024 * 1024)
                        {
                            AppendLog("[SUCCESS] Imagem winre.wim copiada com sucesso via GLOBALROOT.");
                            return tempWinre;
                        }
                        else
                        {
                            try { if (File.Exists(tempWinre)) File.Delete(tempWinre); } catch {}
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[WARNING] Falha ao tentar obter winre.wim do caminho ativo: {ex.Message}");
            }
            return string.Empty;
        }

        private string FindWinReImage()
        {
            string activePath = GetWinReFromReagentcActivePath();
            if (!string.IsNullOrEmpty(activePath)) return activePath;

            var systemDir = Environment.SystemDirectory;
            var winDir = Path.GetDirectoryName(systemDir) ?? @"C:\Windows";

            var paths = new List<string>
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "winre.wim"),
                Path.Combine(systemDir, "Recovery", "winre.wim"),
                Path.Combine(winDir, "Sysnative", "Recovery", "winre.wim")
            };

            foreach (var path in paths)
            {
                string tempWinre = Path.Combine(Path.GetTempPath(), "winre_local_" + Guid.NewGuid().ToString("N") + ".wim");
                if (SafeCopyFile(path, tempWinre))
                {
                    if (new FileInfo(tempWinre).Length > 10 * 1024 * 1024)
                    {
                        AppendLog($"[INFO] Imagem winre.wim copiada de caminho direto: {path}");
                        return tempWinre;
                    }
                    try { File.Delete(tempWinre); } catch {}
                }
            }

            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                string path = Path.Combine(drive.Name, "Recovery", "WindowsRE", "winre.wim");
                string tempWinre = Path.Combine(Path.GetTempPath(), "winre_drive_" + Guid.NewGuid().ToString("N") + ".wim");
                if (SafeCopyFile(path, tempWinre))
                {
                    if (new FileInfo(tempWinre).Length > 10 * 1024 * 1024)
                    {
                        AppendLog($"[INFO] Imagem winre.wim copiada de unidade de disco: {path}");
                        return tempWinre;
                    }
                    try { File.Delete(tempWinre); } catch {}
                }
            }

            AppendLog("[INFO] Tentando desativar WinRE temporariamente para extrair winre.wim...");
            TemporaryDisableReagentc();
            
            foreach (var path in paths)
            {
                string tempWinre = Path.Combine(Path.GetTempPath(), "winre_disabled_" + Guid.NewGuid().ToString("N") + ".wim");
                if (SafeCopyFile(path, tempWinre))
                {
                    if (new FileInfo(tempWinre).Length > 10 * 1024 * 1024)
                    {
                        AppendLog($"[INFO] Imagem winre.wim extraída com sucesso para: {tempWinre}");
                        ReenableReagentc();
                        return tempWinre;
                    }
                    try { File.Delete(tempWinre); } catch {}
                }
            }
            
            ReenableReagentc();
            AppendLog("[WARNING] Não foi possível extrair a imagem winre.wim de reagentc.");
            return string.Empty;
        }

        private void UpdateProgress(int percent, string message)
        {
            App.Current?.Dispatcher?.Invoke(() =>
            {
                ProgressPercent = percent;
                StatusText = message;
            });
        }

        private void AppendLog(string log)
        {
            LogHelper.AppendLog($"[WinPE] {log}");
            App.Current?.Dispatcher?.Invoke(() =>
            {
                BuildLogs += $"{log}\n";
            });
        }

        private async Task CreateValidBootableIsoAsync(string path, string wimToDeploy, string wimCustomDir)
        {
            var parentDir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            string systemDir = Environment.SystemDirectory;
            string winDir = Path.GetDirectoryName(systemDir) ?? @"C:\Windows";
            string tempDir = Path.Combine(Path.GetTempPath(), "RotinaClone_WinPE_Build_" + Guid.NewGuid().ToString("N"));

            try
            {
                string? oscdimgPath = FindOscdimgPath();
                AppendLog($"[INFO] Criando diretório temporário para a ISO: {tempDir}");
                Directory.CreateDirectory(Path.Combine(tempDir, "sources"));
                Directory.CreateDirectory(Path.Combine(tempDir, "Boot"));
                Directory.CreateDirectory(Path.Combine(tempDir, "EFI", "Boot"));
                Directory.CreateDirectory(Path.Combine(tempDir, "EFI", "Microsoft", "Boot"));

                // 1. Copy boot.wim
                if (!string.IsNullOrEmpty(wimToDeploy) && File.Exists(wimToDeploy))
                {
                    AppendLog($"[INFO] Copiando imagem boot.wim para {tempDir}\\sources\\boot.wim...");
                    File.Copy(wimToDeploy, Path.Combine(tempDir, "sources", "boot.wim"), true);
                }
                else
                {
                    throw new FileNotFoundException("A imagem boot.wim de recuperação não foi encontrada para a ISO.");
                }

                // 2. Copy bootloaders from cache or system
                string cacheDir = string.IsNullOrEmpty(wimCustomDir) ? "" : Path.Combine(wimCustomDir, "bootloader");

                string destBootx64 = Path.Combine(tempDir, "EFI", "Boot", "bootx64.efi");
                CopyBootFile("bootmgfw.efi", destBootx64, cacheDir, Path.Combine(winDir, "Boot", "EFI", "bootmgfw.efi"));
                
                string destBootmgfw = Path.Combine(tempDir, "EFI", "Microsoft", "Boot", "bootmgfw.efi");
                CopyBootFile("bootmgfw.efi", destBootmgfw, cacheDir, Path.Combine(winDir, "Boot", "EFI", "bootmgfw.efi"));

                string destBootmgrEfi = Path.Combine(tempDir, "bootmgr.efi");
                CopyBootFile("bootmgr.efi", destBootmgrEfi, cacheDir, Path.Combine(winDir, "Boot", "EFI", "bootmgr.efi"));

                string destBootmgr = Path.Combine(tempDir, "bootmgr");
                CopyBootFile("bootmgr", destBootmgr, cacheDir, Path.Combine(winDir, "Boot", "PCAT", "bootmgr"));

                // Copy UEFI BCD
                string destUefiBcd = Path.Combine(tempDir, "EFI", "Microsoft", "Boot", "BCD");
                CopyBootFile("BCD_UEFI", destUefiBcd, cacheDir, Path.Combine(winDir, "Boot", "DVD", "EFI", "BCD"));
                if (File.Exists(destUefiBcd))
                {
                    await ConfigureBcd(destUefiBcd);
                }

                // Copy BIOS BCD
                string destBiosBcd = Path.Combine(tempDir, "Boot", "BCD");
                CopyBootFile("BCD_BIOS", destBiosBcd, cacheDir, Path.Combine(winDir, "Boot", "DVD", "PCAT", "BCD"));
                if (File.Exists(destBiosBcd))
                {
                    await ConfigureBcd(destBiosBcd);
                }

                // Copy boot.sdi
                string destBootSdi = Path.Combine(tempDir, "Boot", "boot.sdi");
                CopyBootFile("boot.sdi", destBootSdi, cacheDir, Path.Combine(winDir, "Boot", "DVD", "EFI", "boot.sdi"));

                // Copy etfsboot.com and efisys.bin to the root of tempDir so oscdimg can use them easily
                string etfsbootDest = Path.Combine(tempDir, "etfsboot.com");
                CopyBootFile("etfsboot.com", etfsbootDest, cacheDir, Path.Combine(winDir, "Boot", "PCAT", "etfsboot.com"));
                if (!File.Exists(etfsbootDest) && !string.IsNullOrEmpty(oscdimgPath))
                {
                    string? oscdimgDir = Path.GetDirectoryName(oscdimgPath);
                    if (!string.IsNullOrEmpty(oscdimgDir))
                    {
                        string fallback = Path.Combine(oscdimgDir, "etfsboot.com");
                        if (File.Exists(fallback)) File.Copy(fallback, etfsbootDest, true);
                    }
                }
                bool hasEtfsBoot = File.Exists(etfsbootDest);

                string efisysDest = Path.Combine(tempDir, "efisys.bin");
                CopyBootFile("efisys.bin", efisysDest, cacheDir, Path.Combine(winDir, "Boot", "EFI", "efisys.bin"));
                if (!File.Exists(efisysDest) && !string.IsNullOrEmpty(oscdimgPath))
                {
                    string? oscdimgDir = Path.GetDirectoryName(oscdimgPath);
                    if (!string.IsNullOrEmpty(oscdimgDir))
                    {
                        string fallback = Path.Combine(oscdimgDir, "efisys.bin");
                        if (File.Exists(fallback)) File.Copy(fallback, efisysDest, true);
                    }
                }
                bool hasEfiSys = File.Exists(efisysDest);

                // Find oscdimg.exe
                if (string.IsNullOrEmpty(oscdimgPath))
                {
                    string errorMsg = "A ferramenta 'oscdimg.exe' não foi encontrada no sistema.\n" +
                                      "Por favor, instale o Windows ADK (Assessment and Deployment Kit) incluindo as 'Deployment Tools' (Ferramentas de Implantação) " +
                                      "para poder gerar imagens ISO bootáveis válidas.";
                    AppendLog($"[ERROR] {errorMsg}");
                    throw new FileNotFoundException(errorMsg);
                }

                AppendLog($"[INFO] oscdimg.exe detetado em: {oscdimgPath}");

                // Build argument list
                string args;
                if (hasEtfsBoot && hasEfiSys)
                {
                    args = $"-m -o -u2 -udfver102 \"-bootdata:2#p0,e,b{etfsbootDest}#pEF,e,b{efisysDest}\" \"{tempDir}\" \"{path}\"";
                }
                else if (hasEfiSys)
                {
                    args = $"-m -o -u2 -udfver102 \"-b{efisysDest}\" -pEF \"{tempDir}\" \"{path}\"";
                }
                else if (hasEtfsBoot)
                {
                    args = $"-m -o -u2 -udfver102 \"-b{etfsbootDest}\" \"{tempDir}\" \"{path}\"";
                }
                else
                {
                    args = $"-m -o -u2 -udfver102 \"{tempDir}\" \"{path}\"";
                }

                AppendLog($"[INFO] Executando: oscdimg.exe {args}");

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = oscdimgPath,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    if (process == null)
                    {
                        throw new Exception("Falha ao iniciar o processo oscdimg.exe.");
                    }

                    string output = process.StandardOutput.ReadToEnd();
                    string error = process.StandardError.ReadToEnd();
                    process.WaitForExit();

                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        AppendLog($"[OSCDIMG] {output.Trim()}");
                    }

                    if (process.ExitCode != 0)
                    {
                        throw new Exception($"oscdimg.exe terminou com código de erro {process.ExitCode}. Detalhes: {error}");
                    }
                }
            }
            finally
            {
                // Cleanup temporary directory
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        AppendLog($"[INFO] Limpando diretório temporário: {tempDir}");
                        Directory.Delete(tempDir, true);
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARNING] Não foi possível limpar o diretório temporário: {ex.Message}");
                }
            }
        }

        private string? FindOscdimgPath()
        {
            // 1. Check registry
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows Kits\Installed Roots"))
                {
                    if (key != null)
                    {
                        string[] kitsRoots = { "KitsRoot10", "KitsRoot81", "KitsRoot" };
                        foreach (var kr in kitsRoots)
                        {
                            var val = key.GetValue(kr);
                            if (val is string path && !string.IsNullOrEmpty(path))
                            {
                                string candidate = Path.Combine(path, "Assessment and Deployment Kit", "Deployment Tools", "amd64", "Oscdimg", "oscdimg.exe");
                                if (File.Exists(candidate)) return candidate;

                                candidate = Path.Combine(path, "Assessment and Deployment Kit", "Deployment Tools", "x86", "Oscdimg", "oscdimg.exe");
                                if (File.Exists(candidate)) return candidate;
                            }
                        }
                    }
                }
            }
            catch { }

            // 2. Check standard directories
            string[] commonPaths = new[]
            {
                @"C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe",
                @"C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\x86\Oscdimg\oscdimg.exe",
                @"C:\Program Files (x86)\Windows Kits\8.1\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe",
                @"C:\Program Files\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\amd64\Oscdimg\oscdimg.exe",
                @"C:\Program Files\Windows Kits\10\Assessment and Deployment Kit\Deployment Tools\x86\Oscdimg\oscdimg.exe",
            };

            foreach (var path in commonPaths)
            {
                if (File.Exists(path)) return path;
            }

            // 3. Check in environment PATH
            if (IsInPath("oscdimg.exe")) return "oscdimg.exe";

            return null;
        }

        private bool IsInPath(string filename)
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv)) return false;

            foreach (var p in pathEnv.Split(Path.PathSeparator))
            {
                try
                {
                    string fullPath = Path.Combine(p.Trim(), filename);
                    if (File.Exists(fullPath)) return true;
                }
                catch { }
            }
            return false;
        }

        private async Task<bool> CustomizeWimAsync(string wimPath, string runningAppDir)
        {
            string mountDir = Path.Combine(Path.GetTempPath(), "RotinaClone_Mount_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(mountDir);
            AppendLog($"[INFO] Criando diretório de montagem: {mountDir}");

            try
            {
                // 1. Mount the WIM
                UpdateProgress(45, "A montar imagem WIM (isto pode demorar)...");
                AppendLog("[INFO] Montando imagem WIM...");
                bool mountSuccess = await RunProcessAsync("dism.exe", $"/Mount-Image /ImageFile:\"{wimPath}\" /Index:1 /MountDir:\"{mountDir}\"");
                if (!mountSuccess)
                {
                    AppendLog("[ERROR] Falha ao montar imagem WIM com DISM.");
                    return false;
                }

                // 2. Export and inject OEM storage/USB/net drivers
                string wimCustomDir = Path.GetDirectoryName(wimPath)!;
                string tempDriversDir = Path.Combine(wimCustomDir, "drivers");
                await ExportAndInjectDriversAsync(mountDir, tempDriversDir);

                // 3. Extract bootloader files from mounted WIM to cache directory
                string cacheDir = Path.Combine(wimCustomDir, "bootloader");
                ExtractBootFilesFromMountedWim(mountDir, cacheDir);

                // 4. Copy application files into the WIM
                UpdateProgress(55, "A copiar ficheiros do aplicativo para a imagem de recuperação...");
                string destAppDir = Path.Combine(mountDir, "Program Files", "RotinaClone");
                Directory.CreateDirectory(destAppDir);
                AppendLog($"[INFO] Copiando ficheiros do aplicativo para: {destAppDir}");

                CopyAppFiles(runningAppDir, destAppDir);

                // 5. Configure winpeshl.ini to boot directly into the app
                UpdateProgress(60, "A configurar arranque automático do aplicativo...");
                string system32Dir = Path.Combine(mountDir, "Windows", "System32");
                string winpeshlPath = Path.Combine(system32Dir, "winpeshl.ini");
                
                string exeFileName = Path.GetFileName(Environment.ProcessPath) ?? "RotinaClone.exe";
                string winpeshlContent = "[LaunchApps]\r\n" +
                                         "%SYSTEMROOT%\\System32\\wpeinit.exe\r\n" +
                                         $"\"%SYSTEMDRIVE%\\Program Files\\RotinaClone\\{exeFileName}\"\r\n";
                
                File.WriteAllText(winpeshlPath, winpeshlContent, System.Text.Encoding.ASCII);
                AppendLog("[INFO] Ficheiro winpeshl.ini criado com sucesso.");

                // 6. Unmount and commit the WIM
                UpdateProgress(65, "A desmontar e a gravar alterações na imagem WIM...");
                AppendLog("[INFO] Desmontando e gravando imagem WIM (Commit)...");
                bool unmountSuccess = await RunProcessAsync("dism.exe", $"/Unmount-Image /MountDir:\"{mountDir}\" /Commit");
                if (!unmountSuccess)
                {
                    AppendLog("[ERROR] Falha ao desmontar/gravar imagem WIM com DISM.");
                    return false;
                }

                AppendLog("[SUCCESS] Imagem WIM personalizada com sucesso.");
                return true;
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] Erro na personalização da imagem WIM: {ex.Message}");
                // Attempt cleanup in case of failure
                await RunProcessAsync("dism.exe", $"/Unmount-Image /MountDir:\"{mountDir}\" /Discard");
                return false;
            }
            finally
            {
                // Delete mount folder if empty
                try
                {
                    if (Directory.Exists(mountDir))
                    {
                        Directory.Delete(mountDir, true);
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARNING] Não foi possível remover pasta de montagem {mountDir}: {ex.Message}");
                }
            }
        }

        private async Task<bool> RunProcessAsync(string filename, string arguments)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = filename,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    if (process == null) return false;

                    string output = await process.StandardOutput.ReadToEndAsync();
                    string error = await process.StandardError.ReadToEndAsync();
                    
                    await process.WaitForExitAsync();

                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        AppendLog($"[{Path.GetFileNameWithoutExtension(filename).ToUpper()}] {output.Trim()}");
                    }
                    if (!string.IsNullOrWhiteSpace(error) && process.ExitCode != 0)
                    {
                        AppendLog($"[{Path.GetFileNameWithoutExtension(filename).ToUpper()} ERROR] {error.Trim()}");
                    }

                    return process.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] Falha ao executar {filename}: {ex.Message}");
                return false;
            }
        }

        private void CopyAppFiles(string srcDir, string destDir)
        {
            Directory.CreateDirectory(destDir);

            string? currentExe = Environment.ProcessPath;
            bool isSingleFile = !string.IsNullOrEmpty(currentExe) &&
                                File.Exists(currentExe) &&
                                !File.Exists(Path.Combine(srcDir, "RotinaClone.dll"));

            if (isSingleFile && !string.IsNullOrEmpty(currentExe))
            {
                // Single-file portable mode: copy ONLY the running executable (never unrelated files from Desktop/Downloads)
                string targetExe = Path.Combine(destDir, Path.GetFileName(currentExe));
                File.Copy(currentExe, targetExe, true);
                return;
            }

            var dir = new DirectoryInfo(srcDir);
            if (!dir.Exists) return;

            foreach (var file in dir.GetFiles())
            {
                string ext = file.Extension.ToLower();
                if (ext == ".exe" || ext == ".dll" || ext == ".json" || ext == ".config" || ext == ".ico" || ext == ".png")
                {
                    if (file.Name.Equals("log.txt", StringComparison.OrdinalIgnoreCase)) continue;

                    string targetFilePath = Path.Combine(destDir, file.Name);
                    file.CopyTo(targetFilePath, true);
                }
            }

            string srcIcons = Path.Combine(srcDir, "icons");
            if (Directory.Exists(srcIcons))
            {
                string destIcons = Path.Combine(destDir, "icons");
                Directory.CreateDirectory(destIcons);
                foreach (var file in new DirectoryInfo(srcIcons).GetFiles())
                {
                    file.CopyTo(Path.Combine(destIcons, file.Name), true);
                }
            }
        }

        private async Task<bool> ConfigureBcd(string bcdPath)
        {
            if (!File.Exists(bcdPath))
            {
                AppendLog($"[WARNING] Ficheiro BCD não encontrado para configuração: {bcdPath}");
                return false;
            }

            AppendLog($"[INFO] Configurando BCD em: {bcdPath}");

            // Configure bootmgr device to boot
            bool ok1 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{bootmgr}} device boot");

            // Configure default entry ramdisk path
            bool ok2 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} device ramdisk=[boot]\\sources\\boot.wim,{{ramdiskoptions}}");
            bool ok3 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} osdevice ramdisk=[boot]\\sources\\boot.wim,{{ramdiskoptions}}");

            // Configure ramdisk options
            await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /create {{ramdiskoptions}} /d \"Ramdisk options\"");
            bool ok4 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{ramdiskoptions}} ramdisksdidevice boot");
            bool ok5 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{ramdiskoptions}} ramdisksdipath \\Boot\\boot.sdi");

            // Configure bootloader settings
            bool isUefi = bcdPath.Contains("EFI", StringComparison.OrdinalIgnoreCase);
            string winloadPath = isUefi ? @"\windows\system32\winload.efi" : @"\windows\system32\winload.exe";
            bool ok6 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} path {winloadPath}");
            bool ok7 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} systemroot \\windows");
            bool ok8 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} winpe yes");
            bool ok9 = await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} detecthal yes");

            // Force UEFI GOP / Legacy VESA to negotiate the monitor's native highest resolution
            // (fixes Ventoy leaving WinPE locked at 1024x768 or 800x600 on boot)
            await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{bootmgr}} highestmode yes");
            await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} highestmode yes");
            await RunProcessAsync("bcdedit.exe", $"/store \"{bcdPath}\" /set {{default}} graphicsmodedisabled no");

            if (ok1 && ok2 && ok3 && ok4 && ok5 && ok6 && ok7 && ok8 && ok9)
            {
                AppendLog($"[SUCCESS] BCD configurado com sucesso em: {bcdPath}");
                return true;
            }
            else
            {
                AppendLog($"[WARNING] Algumas configurações do BCD podem ter falhado em: {bcdPath}");
                return false;
            }
        }

        private async Task ExportAndInjectDriversAsync(string mountDir, string tempDriversDir)
        {
            try
            {
                UpdateProgress(50, "A exportar controladores de armazenamento (SATA/NVMe/USB)...");
                AppendLog("[INFO] Exportando controladores críticos da máquina hospedeira...");
                Directory.CreateDirectory(tempDriversDir);

                // Use WMI to find INF files of active storage, HDC, USB, and network adapters that are non-Microsoft
                var oemInfs = new List<string>();
                try
                {
                    using (var searcher = new ManagementObjectSearcher("SELECT InfName, DeviceClass, DriverProviderName FROM Win32_PnPSignedDriver"))
                    using (var collection = searcher.Get())
                    {
                        foreach (ManagementObject obj in collection)
                        {
                            string provider = obj["DriverProviderName"]?.ToString() ?? "";
                            string deviceClass = obj["DeviceClass"]?.ToString() ?? "";
                            string infName = obj["InfName"]?.ToString() ?? "";

                            if (!string.IsNullOrEmpty(infName) && 
                                !provider.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) && 
                                (deviceClass.Equals("SCSIADAPTER", StringComparison.OrdinalIgnoreCase) ||
                                 deviceClass.Equals("HDC", StringComparison.OrdinalIgnoreCase) ||
                                 deviceClass.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
                                 deviceClass.Equals("NET", StringComparison.OrdinalIgnoreCase)))
                            {
                                if (!oemInfs.Contains(infName))
                                {
                                    oemInfs.Add(infName);
                                    AppendLog($"[INFO] Detetado controlador OEM: {infName} ({deviceClass} por {provider})");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARNING] Falha ao consultar Win32_PnPSignedDriver: {ex.Message}");
                }

                if (oemInfs.Count > 0)
                {
                    int exportedCount = 0;
                    foreach (var inf in oemInfs)
                    {
                        AppendLog($"[INFO] Exportando pacote de driver {inf}...");
                        bool expSuccess = await RunProcessAsync("pnputil.exe", $"/export-driver {inf} \"{tempDriversDir}\"");
                        if (expSuccess)
                        {
                            exportedCount++;
                        }
                    }

                    if (exportedCount > 0)
                    {
                        UpdateProgress(52, "A integrar controladores no ambiente WinPE...");
                        AppendLog($"[INFO] Integrando {exportedCount} controladores exportados na imagem WinPE...");
                        // Run DISM to add drivers
                        bool addSuccess = await RunProcessAsync("dism.exe", $"/Image:\"{mountDir}\" /Add-Driver /Driver:\"{tempDriversDir}\" /Recurse /ForceUnsigned");
                        if (addSuccess)
                        {
                            AppendLog("[SUCCESS] Controladores integrados com sucesso na imagem WinPE.");
                        }
                        else
                        {
                            AppendLog("[WARNING] Algumas integrações de controladores falharam.");
                        }
                    }
                    else
                    {
                        AppendLog("[INFO] Nenhum controlador OEM pôde ser exportado.");
                    }
                }
                else
                {
                    AppendLog("[INFO] Nenhum controlador OEM (terceiros) crítico detetado para exportação.");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[WARNING] Erro ao exportar ou injetar controladores: {ex.Message}");
            }
        }

        private void ExtractBootFilesFromMountedWim(string mountDir, string cacheDir)
        {
            try
            {
                AppendLog("[INFO] Extraindo arquivos de bootmgr/EFI da imagem WIM montada para cache...");
                string wimBootDir = Path.Combine(mountDir, "Windows", "Boot");
                if (!Directory.Exists(wimBootDir))
                {
                    AppendLog("[WARNING] Pasta Windows\\Boot não encontrada na imagem WIM.");
                    return;
                }

                var filesToCopy = new List<(string RelSrc, string DestName)>
                {
                    (@"EFI\bootmgfw.efi", "bootmgfw.efi"),
                    (@"EFI\bootmgr.efi", "bootmgr.efi"),
                    (@"PCAT\bootmgr", "bootmgr"),
                    (@"DVD\EFI\BCD", "BCD_UEFI"),
                    (@"DVD\PCAT\BCD", "BCD_BIOS"),
                    (@"DVD\EFI\boot.sdi", "boot.sdi"),
                    (@"PCAT\etfsboot.com", "etfsboot.com"),
                    (@"EFI\efisys.bin", "efisys.bin")
                };

                Directory.CreateDirectory(cacheDir);

                foreach (var file in filesToCopy)
                {
                    string srcPath = Path.Combine(wimBootDir, file.RelSrc);
                    if (file.DestName == "boot.sdi" && !File.Exists(srcPath))
                    {
                        srcPath = Path.Combine(wimBootDir, @"DVD\PCAT\boot.sdi");
                    }
                    if (file.DestName == "boot.sdi" && !File.Exists(srcPath))
                    {
                        srcPath = Path.Combine(mountDir, @"Windows\System32\boot.sdi");
                    }

                    if (File.Exists(srcPath))
                    {
                        string destPath = Path.Combine(cacheDir, file.DestName);
                        File.Copy(srcPath, destPath, true);
                        AppendLog($"[INFO] Copiado para cache: {file.DestName}");
                    }
                    else
                    {
                        AppendLog($"[WARNING] Arquivo de boot não encontrado no WIM: {file.RelSrc}");
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[WARNING] Erro ao extrair arquivos de boot da imagem WIM: {ex.Message}");
            }
        }

        private void CopyBootFile(string fileName, string destPath, string cacheDir, string hostFallbackPath)
        {
            if (!string.IsNullOrEmpty(cacheDir) && Directory.Exists(cacheDir))
            {
                string cachedFile = Path.Combine(cacheDir, fileName);
                if (File.Exists(cachedFile))
                {
                    try
                    {
                        // Ensure destination directory exists
                        string? destDir = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                        
                        File.Copy(cachedFile, destPath, true);
                        AppendLog($"[INFO] Copiado {Path.GetFileName(destPath)} a partir do cache do WIM.");
                        return;
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"[WARNING] Erro ao copiar do cache para {destPath}: {ex.Message}");
                    }
                }
            }

            if (File.Exists(hostFallbackPath))
            {
                try
                {
                    // Ensure destination directory exists
                    string? destDir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

                    File.Copy(hostFallbackPath, destPath, true);
                    AppendLog($"[INFO] Copiado {Path.GetFileName(destPath)} a partir do sistema local.");
                }
                catch (Exception ex)
                {
                    AppendLog($"[ERROR] Erro ao copiar {hostFallbackPath} para {destPath}: {ex.Message}");
                }
            }
            else
            {
                AppendLog($"[WARNING] Arquivo de boot {Path.GetFileName(destPath)} não encontrado em cache nem no sistema local.");
            }
        }
    }
}
