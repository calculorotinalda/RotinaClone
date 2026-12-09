using System;
using System.Windows.Input;
using RotinaClone.App.Helpers;

namespace RotinaClone.App.ViewModels
{
    public class LogViewModel : ViewModelBase
    {
        private string _logContent = string.Empty;
        private string _logFilePath = LogHelper.LogFilePath;

        public string LogContent
        {
            get => _logContent;
            set => SetProperty(ref _logContent, value);
        }

        public string LogFilePath
        {
            get => _logFilePath;
            set => SetProperty(ref _logFilePath, value);
        }

        public ICommand RefreshCommand { get; }
        public ICommand ClearLogsCommand { get; }

        public LogViewModel()
        {
            RefreshCommand = new RelayCommand(LoadLogs);
            ClearLogsCommand = new RelayCommand(ClearLogs);

            LogHelper.LogAdded += OnLogAdded;
            LoadLogs();
        }

        private void OnLogAdded(string entry)
        {
            App.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (string.IsNullOrEmpty(LogContent) ||
                    LogContent == "Nenhum registo de log encontrado." ||
                    LogContent == "Registos limpos.")
                {
                    LogContent = entry;
                }
                else
                {
                    LogContent += entry;
                }
            }));
        }

        public void LoadLogs()
        {
            try
            {
                LogFilePath = LogHelper.LogFilePath;
                string content = LogHelper.ReadAllLogs();
                LogContent = string.IsNullOrWhiteSpace(content)
                    ? "Nenhum registo de log encontrado."
                    : content;
            }
            catch (Exception ex)
            {
                LogContent = $"Erro ao ler logs: {ex.Message}";
            }
        }

        private void ClearLogs()
        {
            try
            {
                LogHelper.ClearLogs();
                LogContent = "Registos limpos.";
            }
            catch (Exception ex)
            {
                LogContent = $"Erro ao limpar logs: {ex.Message}";
            }
        }
    }
}
