using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Domain.Models;
using RotinaClone.App.Helpers;
using RotinaClone.Infrastructure.Services;

namespace RotinaClone.App.ViewModels
{
    public class DashboardViewModel : ViewModelBase
    {
        private readonly IDiskService _diskService;
        private readonly WmiMonitorService _wmiMonitor;
        
        private ObservableCollection<DiskInfo> _disks = new ObservableCollection<DiskInfo>();
        private string _osName = "Windows 11";
        private string _osShortTitle = "Windows 11";
        private string _bootTitle = "UEFI Boot";
        private string _bootType = "Modo UEFI (GPT)";
        private int _totalDisksCount;
        private string _systemDiskModel = "Unknown";
        private double _availableSpaceGB;
        private double _totalSpaceGB;
        private bool _isBusy;

        public ObservableCollection<DiskInfo> Disks
        {
            get => _disks;
            set => SetProperty(ref _disks, value);
        }

        public string OsName
        {
            get => _osName;
            set => SetProperty(ref _osName, value);
        }

        public string OsShortTitle
        {
            get => _osShortTitle;
            set => SetProperty(ref _osShortTitle, value);
        }

        public string BootTitle
        {
            get => _bootTitle;
            set => SetProperty(ref _bootTitle, value);
        }

        public string BootType
        {
            get => _bootType;
            set => SetProperty(ref _bootType, value);
        }

        public int TotalDisksCount
        {
            get => _totalDisksCount;
            set => SetProperty(ref _totalDisksCount, value);
        }

        public string SystemDiskModel
        {
            get => _systemDiskModel;
            set => SetProperty(ref _systemDiskModel, value);
        }

        public double AvailableSpaceGB
        {
            get => _availableSpaceGB;
            set => SetProperty(ref _availableSpaceGB, value);
        }

        public double TotalSpaceGB
        {
            get => _totalSpaceGB;
            set => SetProperty(ref _totalSpaceGB, value);
        }

        public bool IsBusy
        {
            get => _isBusy;
            set => SetProperty(ref _isBusy, value);
        }

        public ICommand RefreshCommand { get; }

        public DashboardViewModel(IDiskService diskService)
        {
            _diskService = diskService;
            _wmiMonitor = new WmiMonitorService();
            RefreshCommand = new RelayCommand(async () => await LoadDataAsync());
            
            // Initial asynchronous load
            Task.Run(async () => await LoadDataAsync());
        }

        public async Task LoadDataAsync()
        {
            if (IsBusy) return;
            IsBusy = true;

            try
            {
                string detectedOs = _diskService.GetOperatingSystemName();
                bool isUefi = _diskService.IsUefiBoot();
                OsName = detectedOs;
                OsShortTitle = detectedOs.Contains("Windows 11", StringComparison.OrdinalIgnoreCase)
                    ? "Windows 11"
                    : detectedOs.Contains("Windows 10", StringComparison.OrdinalIgnoreCase)
                        ? "Windows 10"
                        : detectedOs.Contains("Server", StringComparison.OrdinalIgnoreCase)
                            ? "Windows Server"
                            : "Windows";
                BootTitle = isUefi ? "UEFI Boot" : "CSM / Legacy";
                BootType = isUefi ? "Modo UEFI (GPT)" : "Modo CSM / Legacy BIOS (MBR)";

                var rawDisks = await _diskService.GetDisksAsync();
                
                // Fetch dynamic SMART values and temperatures
                foreach (var d in rawDisks)
                {
                    d.Temperature = _wmiMonitor.GetDiskTemperature(d.Index);
                    d.HealthStatus = _wmiMonitor.GetSmartHealth(d.Index);
                    d.LifeRemainingPercent = _wmiMonitor.GetDiskLifeRemaining(d.Index);
                    
                    // Check BitLocker state for each partition
                    foreach (var p in d.Partitions)
                    {
                        p.IsBitLockerEnabled = _wmiMonitor.IsBitLockerEnabled(p.DriveLetter);
                    }
                    d.IsBitLockerEnabled = d.Partitions.Any(p => p.IsBitLockerEnabled);
                }

                // Update properties on UI thread
                App.Current?.Dispatcher?.Invoke(() =>
                {
                    Disks.Clear();
                    double totalFree = 0;
                    double totalSize = 0;

                    foreach (var disk in rawDisks)
                    {
                        Disks.Add(disk);
                        
                        if (disk.IsSystemDisk)
                        {
                            SystemDiskModel = disk.Model;
                        }

                        foreach (var part in disk.Partitions)
                        {
                            totalFree += part.FreeSizeGB;
                            totalSize += part.TotalSizeGB;
                        }
                    }

                    TotalDisksCount = Disks.Count;
                    AvailableSpaceGB = totalFree;
                    TotalSpaceGB = totalSize;
                });

                LogHelper.AppendLog($"[DASHBOARD] {rawDisks.Count} disco(s) físico(s) detetado(s) | Arranque: {BootTitle} ({BootType})");
            }
            catch (Exception ex)
            {
                LogHelper.AppendLog($"[ERROR] Falha ao atualizar Painel Principal: {ex.Message}");
            }
            finally
            {
                IsBusy = false;
            }
        }
    }
}
