using System;
using System.Windows.Input;
using RotinaClone.Domain.Interfaces;
using RotinaClone.App.Helpers;
using RotinaClone.Infrastructure.Services;
using RotinaClone.Infrastructure.Data;
using RotinaClone.Application.Cloning;
using RotinaClone.Application.Services;

namespace RotinaClone.App.ViewModels
{
    public class MainViewModel : ViewModelBase
    {
        // ViewModels
        public DashboardViewModel DashboardVM { get; }
        public CloneWizardViewModel CloneWizardVM { get; }
        public BackupManagerViewModel BackupManagerVM { get; }
        public WinPeCreatorViewModel WinPeCreatorVM { get; }
        public SettingsViewModel SettingsVM { get; }
        public LogViewModel LogVM { get; }

        private ViewModelBase _currentViewModel;
        private string _statusMessage = string.Empty;
        public string StatusMessage
        {
            get => _statusMessage;
            set => SetProperty(ref _statusMessage, value);
        }

        public ViewModelBase CurrentViewModel
        {
            get => _currentViewModel;
            set => SetProperty(ref _currentViewModel, value);
        }

        public ICommand NavigateCommand { get; }

        public MainViewModel()
        {
            // Core Services Initialization
            IDiskService diskService = new WindowsDiskService();
            ISettingsRepository settingsRepo = new SettingsRepository();
            IEmailNotificationService emailService = new EmailNotificationService(settingsRepo);
            ICloningEngine cloningEngine = new CloningEngine();
            IBackupService backupService = new BackupService();

            // Always log application startup so Logs de Sistema immediately shows active session details
            string envTag = ResolutionHelper.IsWinPeEnvironment() ? "WinPE" : "Windows";
            string bootMode = diskService.IsUefiBoot() ? "UEFI (GPT)" : "CSM / Legacy BIOS (MBR)";
            LogHelper.AppendLog($"[INFO] Rotina Clone Enterprise Edition v1.1.0 iniciado | Ambiente: {envTag} | SO: {diskService.GetOperatingSystemName()} | Arranque: {bootMode}");

            // Error reporter lambda to update status message and log
            Action<string> reportError = msg =>
            {
                StatusMessage = msg;
                LogHelper.AppendLog($"[ERROR] {msg}");
            };

            // ViewModel Instantiation
            LogVM = new LogViewModel();
            DashboardVM = new DashboardViewModel(diskService);
            CloneWizardVM = new CloneWizardViewModel(diskService, cloningEngine, reportError, emailService);
            BackupManagerVM = new BackupManagerViewModel(settingsRepo, backupService, reportError, emailService);
            WinPeCreatorVM = new WinPeCreatorViewModel(diskService, reportError);
            SettingsVM = new SettingsViewModel(settingsRepo, emailService);

            // Set default landing page
            _currentViewModel = DashboardVM;

            NavigateCommand = new RelayCommand<string>(Navigate);
        }

        private void Navigate(string destination)
        {
            switch (destination)
            {
                case "Dashboard":
                    CurrentViewModel = DashboardVM;
                    _ = DashboardVM.LoadDataAsync();
                    break;
                case "Clone":
                    CurrentViewModel = CloneWizardVM;
                    _ = CloneWizardVM.LoadDisksAsync();
                    break;
                case "Backup":
                    CurrentViewModel = BackupManagerVM;
                    break;
                case "WinPE":
                    CurrentViewModel = WinPeCreatorVM;
                    break;
                case "Settings":
                    CurrentViewModel = SettingsVM;
                    break;
                case "Logs":
                    LogVM.LoadLogs();
                    CurrentViewModel = LogVM;
                    break;
            }
        }
    }
}
