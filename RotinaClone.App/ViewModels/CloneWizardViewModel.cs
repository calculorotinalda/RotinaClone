using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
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
    public class SelectablePartitionItem : ViewModelBase
    {
        private bool _isSelected;
        private readonly Action _onSelectionChanged;

        public PartitionInfo Partition { get; }
        public bool IsAutoBootManaged { get; }
        public bool IsWindowsOs { get; }
        public bool CanToggle => !IsAutoBootManaged;

        public string DisplayTitle { get; }
        public string RoleBadge { get; }
        public string SizeDetailText { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (!CanToggle) return;
                if (SetProperty(ref _isSelected, value))
                {
                    Partition.IsSelected = value;
                    _onSelectionChanged?.Invoke();
                }
            }
        }

        public SelectablePartitionItem(PartitionInfo partition, bool isWindowsOs, bool isAutoBootManaged, Action onSelectionChanged)
        {
            Partition = partition;
            IsWindowsOs = isWindowsOs;
            IsAutoBootManaged = isAutoBootManaged;
            _onSelectionChanged = onSelectionChanged;
            _isSelected = !isAutoBootManaged;
            partition.IsSelected = _isSelected;

            string cleanName = partition.Name?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(cleanName) || cleanName.Contains('#'))
            {
                cleanName = !string.IsNullOrEmpty(partition.DriveLetter)
                    ? "Disco Local"
                    : (partition.PartitionType.Equals("EFI", StringComparison.OrdinalIgnoreCase)
                        ? "Sistema EFI"
                        : partition.PartitionType.Equals("Recovery", StringComparison.OrdinalIgnoreCase)
                            ? "Recuperação"
                            : $"Partição {partition.Index + 1}");
            }

            DisplayTitle = string.IsNullOrEmpty(partition.DriveLetter)
                ? cleanName
                : $"{cleanName} ({partition.DriveLetter})";

            RoleBadge = isAutoBootManaged
                ? "Arranque Automático"
                : (isWindowsOs ? "SO Windows" : "Dados");

            SizeDetailText = isAutoBootManaged
                ? $"{partition.TotalSizeGB:F2} GB • {partition.FileSystem} (gerida automaticamente conforme UEFI/CSM)"
                : $"{partition.UsedSizeGB:F1} GB usados / {partition.TotalSizeGB:F1} GB total • {partition.FileSystem}";
        }

        public void SetSelectedSilently(bool selected)
        {
            if (!CanToggle) return;
            if (_isSelected != selected)
            {
                _isSelected = selected;
                Partition.IsSelected = selected;
                OnPropertyChanged(nameof(IsSelected));
            }
        }
    }

    public class CloneWizardViewModel : ViewModelBase
    {
        private readonly IDiskService _diskService;
        private readonly ICloningEngine _cloningEngine;
        private readonly IEmailNotificationService? _emailService;
        private CancellationTokenSource? _cts;
        private readonly Action<string> _reportError;

        private int _currentStep = 1; // 1 = Source Select, 2 = Target Select, 3 = Review Options, 4 = Progress
        private ObservableCollection<DiskInfo> _availableDisks = new ObservableCollection<DiskInfo>();
        private ObservableCollection<SelectablePartitionItem> _sourcePartitions = new ObservableCollection<SelectablePartitionItem>();

        private DiskInfo? _selectedSourceDisk;
        private DiskInfo? _selectedDestinationDisk;

        private bool _isSectorBySector = false;
        private bool _isIntelligent = true;
        private bool _resizePartitions = true;
        private BootMode _selectedBootMode = BootMode.Auto;
        private string _detectedBootModeText = "UEFI (GPT)";
        private string _resizePreviewText = "Auto-ajuste ativo: as partições serão ajustadas automaticamente ao disco de destino.";
        private string _partitionSelectionSummary = "Selecione um disco de origem para escolher as partições.";
        private string _selectedPartitionsShortText = "Todas as partições";
        private bool _isPartialPartitionSelection = false;
        private bool _hasWindowsPartitionOnSource = false;
        private bool _hasDataPartitionOnSource = false;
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

        public ObservableCollection<SelectablePartitionItem> SourcePartitions
        {
            get => _sourcePartitions;
            set => SetProperty(ref _sourcePartitions, value);
        }

        public DiskInfo? SelectedSourceDisk
        {
            get => _selectedSourceDisk;
            set
            {
                if (SetProperty(ref _selectedSourceDisk, value))
                {
                    OnPropertyChanged(nameof(HasSourceDiskSelected));
                    PopulateSourcePartitions(value);
                    UpdateStepNavigationState();
                    UpdateResizePreview();
                }
            }
        }

        public bool HasSourceDiskSelected => _selectedSourceDisk != null;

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

        public string PartitionSelectionSummary
        {
            get => _partitionSelectionSummary;
            set => SetProperty(ref _partitionSelectionSummary, value);
        }

        public string SelectedPartitionsShortText
        {
            get => _selectedPartitionsShortText;
            set => SetProperty(ref _selectedPartitionsShortText, value);
        }

        public bool IsPartialPartitionSelection
        {
            get => _isPartialPartitionSelection;
            set => SetProperty(ref _isPartialPartitionSelection, value);
        }

        public bool HasWindowsPartitionOnSource
        {
            get => _hasWindowsPartitionOnSource;
            set => SetProperty(ref _hasWindowsPartitionOnSource, value);
        }

        public bool HasDataPartitionOnSource
        {
            get => _hasDataPartitionOnSource;
            set => SetProperty(ref _hasDataPartitionOnSource, value);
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
        public ICommand SelectAllPartitionsCommand { get; }
        public ICommand SelectWindowsOnlyCommand { get; }
        public ICommand SelectDataOnlyCommand { get; }

        public Action<double, double>? OnSpeedUpdated { get; set; }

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
            SelectAllPartitionsCommand = new RelayCommand(SelectAllPartitions);
            SelectWindowsOnlyCommand = new RelayCommand(SelectWindowsOnlyPartitions);
            SelectDataOnlyCommand = new RelayCommand(SelectDataOnlyPartitions);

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
                int? prevSourceIdx = SelectedSourceDisk?.Index;
                int? prevDestIdx = SelectedDestinationDisk?.Index;

                AvailableDisks.Clear();
                foreach (var d in list) AvailableDisks.Add(d);

                if (prevSourceIdx.HasValue)
                    SelectedSourceDisk = AvailableDisks.FirstOrDefault(d => d.Index == prevSourceIdx.Value);
                if (prevDestIdx.HasValue)
                    SelectedDestinationDisk = AvailableDisks.FirstOrDefault(d => d.Index == prevDestIdx.Value);
            });
        }

        private void PopulateSourcePartitions(DiskInfo? disk)
        {
            SourcePartitions.Clear();
            HasWindowsPartitionOnSource = false;
            HasDataPartitionOnSource = false;

            if (disk == null || disk.Partitions == null || disk.Partitions.Count == 0)
            {
                PartitionSelectionSummary = disk == null
                    ? "Selecione um disco de origem para escolher as partições."
                    : "Este disco não possui partições formatadas detetadas.";
                SelectedPartitionsShortText = "Nenhuma partição";
                IsPartialPartitionSelection = false;
                return;
            }

            foreach (var part in disk.Partitions)
            {
                bool hasLetter = !string.IsNullOrWhiteSpace(part.DriveLetter);
                bool isAutoBoot = !hasLetter &&
                                  (part.PartitionType.Equals("EFI", StringComparison.OrdinalIgnoreCase) ||
                                   part.PartitionType.Equals("MSR", StringComparison.OrdinalIgnoreCase) ||
                                   part.PartitionType.Equals("Recovery", StringComparison.OrdinalIgnoreCase) ||
                                   part.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase) && part.TotalSizeGB < 1.0);

                bool isWindowsOs = false;
                if (hasLetter)
                {
                    try
                    {
                        isWindowsOs = Directory.Exists(Path.Combine(part.DriveLetter.TrimEnd('\\') + "\\", "Windows"));
                    }
                    catch { }
                }

                var item = new SelectablePartitionItem(part, isWindowsOs, isAutoBoot, OnPartitionSelectionChanged);
                SourcePartitions.Add(item);
            }

            HasWindowsPartitionOnSource = SourcePartitions.Any(p => p.CanToggle && p.IsWindowsOs);
            HasDataPartitionOnSource = SourcePartitions.Any(p => p.CanToggle && !p.IsWindowsOs);

            OnPartitionSelectionChanged();
        }

        private void SelectAllPartitions()
        {
            foreach (var item in SourcePartitions.Where(p => p.CanToggle))
            {
                item.SetSelectedSilently(true);
            }
            OnPartitionSelectionChanged();
        }

        private void SelectWindowsOnlyPartitions()
        {
            if (!HasWindowsPartitionOnSource) return;
            foreach (var item in SourcePartitions.Where(p => p.CanToggle))
            {
                item.SetSelectedSilently(item.IsWindowsOs);
            }
            OnPartitionSelectionChanged();
        }

        private void SelectDataOnlyPartitions()
        {
            if (!HasDataPartitionOnSource) return;
            foreach (var item in SourcePartitions.Where(p => p.CanToggle))
            {
                item.SetSelectedSilently(!item.IsWindowsOs);
            }
            OnPartitionSelectionChanged();
        }

        private void OnPartitionSelectionChanged()
        {
            var toggleable = SourcePartitions.Where(p => p.CanToggle).ToList();
            var selected = toggleable.Where(p => p.IsSelected).ToList();

            IsPartialPartitionSelection = toggleable.Count > 0 && selected.Count > 0 && selected.Count < toggleable.Count;

            // Partial partition selection uses Intelligent Cloner automatically
            if (IsPartialPartitionSelection && IsSectorBySector)
            {
                IsIntelligent = true;
            }

            if (toggleable.Count == 0)
            {
                PartitionSelectionSummary = "Disco sem partições com letra montada.";
                SelectedPartitionsShortText = "Disco completo";
            }
            else if (selected.Count == 0)
            {
                PartitionSelectionSummary = "⚠ Selecione pelo menos uma partição para continuar.";
                SelectedPartitionsShortText = "Nenhuma partição selecionada";
            }
            else
            {
                double usedGb = selected.Sum(p => p.Partition.UsedSizeGB);
                double totalGb = selected.Sum(p => p.Partition.TotalSizeGB);
                bool includesWin = selected.Any(p => p.IsWindowsOs);

                string bootHint = includesWin
                    ? "Arranque Windows (UEFI/CSM) recriado automaticamente"
                    : "Apenas partição(ões) de dados (sem partição de arranque)";

                PartitionSelectionSummary = $"{selected.Count} de {toggleable.Count} partições selecionadas • {usedGb:F1} GB usados ({totalGb:F1} GB originais) • {bootHint}";
                SelectedPartitionsShortText = selected.Count == toggleable.Count
                    ? $"Todas ({string.Join(", ", selected.Select(s => s.DisplayTitle))})"
                    : $"Seletivo ({selected.Count}/{toggleable.Count}): {string.Join(", ", selected.Select(s => s.DisplayTitle))}";
            }

            UpdateStepNavigationState();
            UpdateResizePreview();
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
                var toggleable = SourcePartitions.Where(p => p.CanToggle).ToList();
                bool hasValidSelection = toggleable.Count == 0 || toggleable.Any(p => p.IsSelected);
                CanNavigateNext = SelectedSourceDisk != null && hasValidSelection;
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
            var selected = SourcePartitions.Where(p => p.CanToggle && p.IsSelected).ToList();

            if (SelectedSourceDisk == null || SelectedDestinationDisk == null)
            {
                ResizePreviewText = ResizePartitions
                    ? "Auto-ajuste ativo: as partições selecionadas serão ajustadas automaticamente à capacidade do disco de destino."
                    : "Auto-ajuste desativado: mantém o tamanho original das partições selecionadas.";
                return;
            }

            double srcOrigGb = selected.Count > 0
                ? selected.Sum(p => p.Partition.TotalSizeGB)
                : SelectedSourceDisk.TotalSizeGB;
            double srcUsedGb = selected.Count > 0
                ? selected.Sum(p => p.Partition.UsedSizeGB)
                : 0;
            double dstGb = SelectedDestinationDisk.TotalSizeGB;

            if (srcUsedGb > 0 && srcUsedGb + 0.5 > dstGb)
            {
                ResizePreviewText = $"⚠ Atenção: os dados utilizados nas partições selecionadas ({srcUsedGb:F1} GB) excedem a capacidade do destino ({dstGb:F1} GB). Desmarque partições de dados ou escolha um disco maior.";
                return;
            }

            if (!ResizePartitions)
            {
                ResizePreviewText = $"Tamanho original mantido ({srcOrigGb:F1} GB). Espaço extra no destino ficará não alocado.";
            }
            else if (dstGb > srcOrigGb + 1.0)
            {
                ResizePreviewText = $"Expansão automática ativa: {srcOrigGb:F1} GB selecionados → {dstGb:F1} GB no destino (todo o espaço será aproveitado).";
            }
            else if (dstGb < srcOrigGb - 1.0)
            {
                ResizePreviewText = $"Ajuste automático ativo: {srcOrigGb:F1} GB ({srcUsedGb:F1} GB usados) → {dstGb:F1} GB no destino (partições ajustadas automaticamente).";
            }
            else
            {
                ResizePreviewText = $"Auto-ajuste ativo ({srcOrigGb:F1} GB → {dstGb:F1} GB): partições selecionadas ajustadas automaticamente.";
            }
        }

        private async Task StartCloningAsync()
        {
            if (SelectedSourceDisk == null || SelectedDestinationDisk == null) return;

            var toggleable = SourcePartitions.Where(p => p.CanToggle).ToList();
            var selectedItems = toggleable.Where(p => p.IsSelected).ToList();
            bool selectiveSubset = toggleable.Count > 0 && selectedItems.Count > 0 && selectedItems.Count < toggleable.Count;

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
            OperationLogs += $"[INFO] Partições: {SelectedPartitionsShortText}\n";
            OperationLogs += $"[INFO] Modo de Arranque: {bootModeLabel}\n";
            OperationLogs += $"[INFO] Auto-ajuste de tamanho do disco: {(ResizePartitions ? "ATIVADO" : "DESATIVADO")}\n";
            OperationLogs += $"[INFO] Modo Simulação: {IsSimulation}\n";

            LogHelper.AppendLog($"[CLONE] Sessão iniciada | Origem: Disk {SelectedSourceDisk.Index} ({SelectedSourceDisk.Model}) -> Destino: Disk {SelectedDestinationDisk.Index} ({SelectedDestinationDisk.Model}) | Partições: {SelectedPartitionsShortText} | Boot: {bootModeLabel} | Auto-ajuste: {ResizePartitions} | Simulação: {IsSimulation}");

            _cts = new CancellationTokenSource();

            var options = new CloneOptions
            {
                SourceDiskIndex = SelectedSourceDisk.Index,
                DestinationDiskIndex = SelectedDestinationDisk.Index,
                SelectedDriveLetters = selectiveSubset
                    ? selectedItems.Where(p => !string.IsNullOrWhiteSpace(p.Partition.DriveLetter)).Select(p => p.Partition.DriveLetter).ToList()
                    : new List<string>(),
                SelectedPartitionIndices = selectiveSubset
                    ? selectedItems.Select(p => p.Partition.Index).ToList()
                    : new List<int>(),
                IsSectorBySector = IsSectorBySector && !selectiveSubset,
                IsIntelligent = IsIntelligent || selectiveSubset,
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
                        else if (remaining <= TimeSpan.Zero || (bytesCopied <= 0 && speedMb <= 0.01))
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
                        $"Estado: {StatusText}\r\nOrigem: Disk {SelectedSourceDisk.Index} ({SelectedSourceDisk.Model})\r\nDestino: Disk {SelectedDestinationDisk.Index} ({SelectedDestinationDisk.Model})\r\nPartições: {SelectedPartitionsShortText}\r\nModo de Arranque: {bootModeLabel}\r\nAuto-ajuste: {(ResizePartitions ? "Sim" : "Não")}\r\nTempo decorrido: {ElapsedTimeText}\r\nDetalhes: {CurrentOperationText}");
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
                        $"A clonagem falhou.\r\nOrigem: Disk {SelectedSourceDisk.Index} ({SelectedSourceDisk.Model})\r\nDestino: Disk {SelectedDestinationDisk.Index} ({SelectedDestinationDisk.Model})\r\nPartições: {SelectedPartitionsShortText}\r\nErro: {ex.Message}");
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
