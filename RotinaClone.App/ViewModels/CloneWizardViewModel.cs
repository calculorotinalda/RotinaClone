using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Domain.Models;
using RotinaClone.App.Helpers;
using RotinaClone.Application.Cloning;

namespace RotinaClone.App.ViewModels
{
    public class CloneWizardViewModel : ViewModelBase
    {
        private readonly IDiskService _diskService;
        private readonly ICloningEngine _cloningEngine;
        private readonly IEmailNotificationService? _emailService;
        private CancellationTokenSource? _cts;
        private readonly Action<string> _reportError;

        private int _currentStep = 1; // 1 = Source Select, 2 = Target Select, 3 = Review Options, 4 = Progress
        private ObservableCollection<DiskInfo> _availableDisks = new ObservableCollection<DiskInfo>();
        
        private DiskInfo? _selectedSourceDisk;
        private DiskInfo? _selectedDestinationDisk;
        
        private bool _isSectorBySector = false;
        private bool _isIntelligent = true;
        private bool _resizePartitions = true;
        private BootMode _selectedBootMode = BootMode.Auto;
        private string _detectedBootModeText = "UEFI (GPT)";
        private string _resizePreviewText = "Auto-ajuste ativo: as partições serão ajustadas automaticamente ao disco de destino.";
        private bool _align4K = true;
        private bool _useVss = true;
        private bool _verifyIntegrity = true;
        private bool _isSimulation = true; // Safety default switch

        private string _statusText = "Pronto";
        private int _progressPercent = 0;
        private string _speedText = "0.0 MB/s";
        private string _elapsedTimeText = "00:00:00";
        private string _remainingTimeText = "00:00:00";
        private string _copiedSummaryText = "0.0 GB / 0.0 GB";
        private string _currentOperationText = string.Empty;
        private string _operationLogs = string.Empty;

        private bool _canNavigateNext = false;
        private bool _isCloningRunning = false;
        private bool _isCloningComplete = false;

        public int CurrentStep
        {
            get => _currentStep;
            set { SetProperty(ref _currentStep, value); UpdateStepNavigationState(); }
        }

        public ObservableCollection<DiskInfo> AvailableDisks
        {
            get => _availableDisks;
            set => SetProperty(ref _availableDisks, value);
        }

        public DiskInfo? SelectedSourceDisk
        {
            get => _selectedSourceDisk;
            set { SetProperty(ref _selectedSourceDisk, value); UpdateStepNavigationState(); UpdateResizePreview(); }
        }

        public DiskInfo? SelectedDestinationDisk
        {
            get => _selectedDestinationDisk;
            set { SetProperty(ref _selectedDestinationDisk, value); UpdateStepNavigationState(); UpdateResizePreview(); }
        }

        public bool IsSectorBySector
        {
            get => _isSectorBySector;
            set { SetProperty(ref _isSectorBySector, value); if (value) IsIntelligent = false; }
        }

        public bool IsIntelligent
        {
            get => _isIntelligent;
            set { SetProperty(ref _isIntelligent, value); if (value) IsSectorBySector = false; }
        }

        public bool ResizePartitions
        {
            get => _resizePartitions;
            set { SetProperty(ref _resizePartitions, value); UpdateResizePreview(); }
        }

        public string ResizePreviewText
        {
            get => _resizePreviewText;
            set => SetProperty(ref _resizePreviewText, value);
        }

        public string DetectedBootModeText
        {
            get => _detectedBootModeText;
            set => SetProperty(ref _detectedBootModeText, value);
        }

        public BootMode SelectedBootMode
        {
            get => _selectedBootMode;
            set
            {
                if (SetProperty(ref _selectedBootMode, value))
                {
                    OnPropertyChanged(nameof(IsBootModeAuto));
                    OnPropertyChanged(nameof(IsBootModeUefi));
                    OnPropertyChanged(nameof(IsBootModeCsm));
                }
            }
        }

        public bool IsBootModeAuto
        {
            get => _selectedBootMode == BootMode.Auto;
            set { if (value) SelectedBootMode = BootMode.Auto; }
        }

        public bool IsBootModeUefi
        {
            get => _selectedBootMode == BootMode.Uefi;
            set { if (value) SelectedBootMode = BootMode.Uefi; }
        }

        public bool IsBootModeCsm
        {
            get => _selectedBootMode == BootMode.Csm;
            set { if (value) SelectedBootMode = BootMode.Csm; }
        }

        public bool Align4K { get => _align4K; set => SetProperty(ref _align4K, value); }
        public bool UseVss { get => _useVss; set => SetProperty(ref _useVss, value); }
        public bool VerifyIntegrity { get => _verifyIntegrity; set => SetProperty(ref _verifyIntegrity, value); }
        public bool IsSimulation { get => _isSimulation; set => SetProperty(ref _isSimulation, value); }

        public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
        public int ProgressPercent { get => _progressPercent; set => SetProperty(ref _progressPercent, value); }
        public string SpeedText { get => _speedText; set => SetProperty(ref _speedText, value); }
        public string ElapsedTimeText { get => _elapsedTimeText; set => SetProperty(ref _elapsedTimeText, value); }
        public string RemainingTimeText { get => _remainingTimeText; set => SetProperty(ref _remainingTimeText, value); }
        public string CopiedSummaryText { get => _copiedSummaryText; set => SetProperty(ref _copiedSummaryText, value); }
        public string CurrentOperationText { get => _currentOperationText; set => SetProperty(ref _currentOperationText, value); }
        public string OperationLogs
        {
            get => _operationLogs;
            set => SetProperty(ref _operationLogs, value);
        }

        public bool CanNavigateNext { get => _canNavigateNext; set => SetProperty(ref _canNavigateNext, value); }
        public bool IsCloningRunning { get => _isCloningRunning; set => SetProperty(ref _isCloningRunning, value); }
        public bool IsCloningComplete { get => _isCloningComplete; set => SetProperty(ref _isCloningComplete, value); }

        public ICommand NextCommand { get; }
        public ICommand BackCommand { get; }
        public ICommand StartCommand { get; }
        public ICommand CancelCommand { get; }

        public Action<double, double>? OnSpeedUpdated { get; set; } // Event hooks for real-time speed chart

        public CloneWizardViewModel(
            IDiskService diskService,
            ICloningEngine cloningEngine,
            Action<string> reportError,
            IEmailNotificationService? emailService = null)
        {
            _diskService = diskService;
            _cloningEngine = cloningEngine;
            _emailService = emailService;
            _reportError = reportError;

            NextCommand = new RelayCommand(NextStep);
            BackCommand = new RelayCommand(PrevStep);
            StartCommand = new RelayCommand(async () => await StartCloningAsync());
            CancelCommand = new RelayCommand(CancelCloning);

            DetectedBootModeText = _diskService.IsUefiBoot()
                ? "UEFI (GPT)"
                : "CSM / Legacy BIOS (MBR)";

            try
            {
                Task.Run(async () => await LoadDisksAsync());
            }
            catch (Exception ex)
            {
                _reportError?.Invoke($"Erro ao carregar discos: {ex.Message}");
            }
        }

        public async Task LoadDisksAsync()
        {
            var list = await _diskService.GetDisksAsync();
            App.Current?.Dispatcher?.Invoke(() =>
            {
                AvailableDisks.Clear();
                foreach (var d in list) AvailableDisks.Add(d);
            });
        }

        private void NextStep()
        {
            if (CurrentStep < 3)
            {
                CurrentStep++;
            }
        }

        private void PrevStep()
        {
            if (CurrentStep > 1 && !IsCloningRunning)
            {
                CurrentStep--;
            }
        }

        private void UpdateStepNavigationState()
        {
            if (CurrentStep == 1)
            {
                CanNavigateNext = SelectedSourceDisk != null;
            }
            else if (CurrentStep == 2)
            {
                CanNavigateNext = SelectedDestinationDisk != null && SelectedDestinationDisk != SelectedSourceDisk;
            }
            else
            {
                CanNavigateNext = true;
            }
        }

        private void UpdateResizePreview()
        {
            if (SelectedSourceDisk == null || SelectedDestinationDisk == null)
            {
                ResizePreviewText = ResizePartitions
                    ? "Auto-ajuste ativo: as partições serão ajustadas automaticamente à capacidade do disco de destino."
                    : "Auto-ajuste desativado: mantém o tamanho original das partições.";
                return;
            }

            double srcGb = SelectedSourceDisk.TotalSizeGB;
            double dstGb = SelectedDestinationDisk.TotalSizeGB;

            if (!ResizePartitions)
            {
                ResizePreviewText = $"Tamanho original mantido ({srcGb:F1} GB). Espaço extra no destino ficará não alocado.";
            }
            else if (dstGb > srcGb + 1.0)
            {
                ResizePreviewText = $"Expansão automática ativa: {srcGb:F1} GB → {dstGb:F1} GB (todo o espaço do disco de destino será aproveitado).";
            }
            else if (dstGb < srcGb - 1.0)
            {
                ResizePreviewText = $"Ajuste automático ativo: {srcGb:F1} GB → {dstGb:F1} GB (partições reduzidas automaticamente para caber no destino).";
            }
            else
            {
                ResizePreviewText = $"Auto-ajuste ativo ({srcGb:F1} GB → {dstGb:F1} GB): partições ajustadas automaticamente.";
            }
        }

        private async Task StartCloningAsync()
        {
            if (SelectedSourceDisk == null || SelectedDestinationDisk == null) return;

            CurrentStep = 4; // Move to progress screen
            IsCloningRunning = true;
            IsCloningComplete = false;
            ProgressPercent = 0;
            SpeedText = "0.0 MB/s";
            ElapsedTimeText = "00:00:00";
            RemainingTimeText = "A calcular...";
            CopiedSummaryText = "0.0 GB / 0.0 GB";

            string bootModeLabel = SelectedBootMode switch
            {
                BootMode.Uefi => "UEFI (GPT)",
                BootMode.Csm => "CSM / Legacy BIOS (MBR)",
                _ => $"Automático ({DetectedBootModeText})"
            };

            OperationLogs = $"[INFO] Sessão iniciada às {DateTime.Now:HH:mm:ss}\n";
            OperationLogs += $"[INFO] Origem: Disk {SelectedSourceDisk.Index} ({SelectedSourceDisk.Model} - {SelectedSourceDisk.TotalSizeGB:F1} GB)\n";
            OperationLogs += $"[INFO] Destino: Disk {SelectedDestinationDisk.Index} ({SelectedDestinationDisk.Model} - {SelectedDestinationDisk.TotalSizeGB:F1} GB)\n";
            OperationLogs += $"[INFO] Modo de Arranque: {bootModeLabel}\n";
            OperationLogs += $"[INFO] Auto-ajuste de tamanho do disco: {(ResizePartitions ? "ATIVADO" : "DESATIVADO")}\n";
            OperationLogs += $"[INFO] Modo Simulação: {IsSimulation}\n";

            LogHelper.AppendLog($"[CLONE] Sessão iniciada | Origem: Disk {SelectedSourceDisk.Index} ({SelectedSourceDisk.Model}) -> Destino: Disk {SelectedDestinationDisk.Index} ({SelectedDestinationDisk.Model}) | Boot: {bootModeLabel} | Auto-ajuste: {ResizePartitions} | Simulação: {IsSimulation}");

            _cts = new CancellationTokenSource();

            var options = new CloneOptions
            {
                SourceDiskIndex = SelectedSourceDisk.Index,
                DestinationDiskIndex = SelectedDestinationDisk.Index,
                IsSectorBySector = IsSectorBySector,
                IsIntelligent = IsIntelligent,
                ResizePartitions = ResizePartitions,
                TargetBootMode = SelectedBootMode,
                Align4K = Align4K,
                UseVss = UseVss,
                VerifyIntegrity = VerifyIntegrity,
                IsSimulation = IsSimulation
            };

            try
            {
                await _cloningEngine.StartCloneAsync(options, (session) =>
                {
                    int pct = session.PercentComplete;
                    string status = session.Status;
                    string op = session.CurrentOperation;
                    double speedMb = session.CurrentSpeedMB;
                    TimeSpan elapsed = session.ElapsedTime;
                    TimeSpan remaining = session.EstimatedTimeRemaining;
                    long bytesCopied = session.BytesCopied;
                    long totalBytes = session.TotalBytesToCopy;
                    string logMsg = session.LogMessage;

                    App.Current?.Dispatcher?.Invoke(() =>
                    {
                        ProgressPercent = pct;
                        StatusText = status;
                        CurrentOperationText = op;
                        SpeedText = $"{speedMb:F1} MB/s";
                        ElapsedTimeText = FormatDuration(elapsed);

                        if (status == "Completed")
                        {
                            RemainingTimeText = "00:00:00";
                        }
                        else if (bytesCopied <= 0 || speedMb <= 0.01)
                        {
                            RemainingTimeText = "A calcular...";
                        }
                        else
                        {
                            RemainingTimeText = FormatDuration(remaining);
                        }

                        double copiedGb = bytesCopied / (1024.0 * 1024.0 * 1024.0);
                        double totalGb = totalBytes / (1024.0 * 1024.0 * 1024.0);
                        CopiedSummaryText = $"{copiedGb:F1} GB / {totalGb:F1} GB";

                        if (!string.IsNullOrEmpty(logMsg))
                        {
                            OperationLogs += $"[LOG] {logMsg}\n";
                            LogHelper.AppendLog($"[CLONE] {logMsg}");
                        }

                        // Trigger visual chart update if hooks exist
                        if (status == "Running" && speedMb > 0)
                        {
                            OnSpeedUpdated?.Invoke(speedMb, speedMb * 0.95);
                        }
                    });
                }, _cts.Token);

                App.Current?.Dispatcher?.Invoke(() =>
                {
                    IsCloningRunning = false;
                    IsCloningComplete = true;
                    OperationLogs += $"[SUCCESS] Operação finalizada com estado: {StatusText}\n";
                });
                LogHelper.AppendLog($"[CLONE] Operação finalizada com estado: {StatusText} | {CurrentOperationText}");

                if (_emailService != null)
                {
                    var mailRes = await _emailService.SendNotificationIfEnabledAsync(
                        $"[Rotina Clone] Clonagem finalizada ({StatusText})",
                        $"Estado: {StatusText}\r\nOrigem: Disk {SelectedSourceDisk.Index} ({SelectedSourceDisk.Model})\r\nDestino: Disk {SelectedDestinationDisk.Index} ({SelectedDestinationDisk.Model})\r\nModo de Arranque: {bootModeLabel}\r\nAuto-ajuste: {(ResizePartitions ? "Sim" : "Não")}\r\nTempo decorrido: {ElapsedTimeText}\r\nDetalhes: {CurrentOperationText}");
                    if (mailRes.Success)
                    {
                        LogHelper.AppendLog($"[SMTP] {mailRes.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                App.Current?.Dispatcher?.Invoke(() =>
                {
                    StatusText = "Cancelado";
                    CurrentOperationText = "Clonagem abortada pelo utilizador.";
                    IsCloningRunning = false;
                    OperationLogs += "[WARNING] Operação cancelada pelo utilizador.\n";
                });
                LogHelper.AppendLog("[CLONE] [WARNING] Operação cancelada pelo utilizador.");
            }
            catch (Exception ex)
            {
                App.Current?.Dispatcher?.Invoke(() =>
                {
                    StatusText = "Falhou";
                    CurrentOperationText = $"Erro: {ex.Message}";
                    IsCloningRunning = false;
                    OperationLogs += $"[ERROR] Erro na clonagem: {ex.Message}\n";
                });
                LogHelper.AppendLog($"[CLONE] [ERROR] Erro na clonagem: {ex.Message}");

                if (_emailService != null)
                {
                    await _emailService.SendNotificationIfEnabledAsync(
                        "[Rotina Clone] ERRO na Clonagem de Disco",
                        $"A clonagem falhou.\r\nOrigem: Disk {SelectedSourceDisk.Index} ({SelectedSourceDisk.Model})\r\nDestino: Disk {SelectedDestinationDisk.Index} ({SelectedDestinationDisk.Model})\r\nErro: {ex.Message}");
                }
            }
        }

        private static string FormatDuration(TimeSpan ts)
        {
            if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
            int totalHours = (int)ts.TotalHours;
            return $"{totalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        }

        private void CancelCloning()
        {
            _cts?.Cancel();
        }
    }
}
