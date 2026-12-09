using System;
using System.Threading.Tasks;
using System.Windows.Input;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Domain.Models;
using RotinaClone.App.Helpers;

namespace RotinaClone.App.ViewModels
{
    public class SettingsViewModel : ViewModelBase
    {
        private readonly ISettingsRepository _settingsRepo;
        private readonly IEmailNotificationService _emailService;

        private bool _isDarkMode = true;
        private bool _isSimulationMode = true;
        private bool _isEmailEnabled = false;
        private string _smtpServer = string.Empty;
        private int _smtpPort = 587;
        private bool _smtpUseSsl = true;
        private bool _smtpRequiresAuth = true;
        private string _smtpUsername = string.Empty;
        private string _smtpPassword = string.Empty;
        private string _smtpFromEmail = string.Empty;
        private string _smtpEmail = string.Empty;
        private bool _showSmtpPassword = false;
        private bool _isTestingEmail = false;
        private string _smtpStatusMessage = string.Empty;

        public event Action<string>? SmtpPasswordLoaded;

        public bool IsDarkMode
        {
            get => _isDarkMode;
            set
            {
                if (SetProperty(ref _isDarkMode, value))
                {
                    ThemeManager.SwitchTheme(value);
                    _ = SaveSettingSafeAsync("Theme", value ? "Dark" : "Light");
                    LogHelper.AppendLog($"[SETTINGS] Tema alterado para: {(value ? "Escuro" : "Claro")}");
                }
            }
        }

        public bool IsSimulationMode
        {
            get => _isSimulationMode;
            set
            {
                if (SetProperty(ref _isSimulationMode, value))
                {
                    _ = SaveSettingSafeAsync("SimulationMode", value.ToString());
                    LogHelper.AppendLog($"[SETTINGS] Simulação de Segurança: {(value ? "Ativada" : "Desativada")}");
                }
            }
        }

        public bool IsEmailEnabled
        {
            get => _isEmailEnabled;
            set
            {
                if (SetProperty(ref _isEmailEnabled, value))
                {
                    _ = SaveSettingSafeAsync("EmailEnabled", value.ToString());
                    LogHelper.AppendLog($"[SETTINGS] Notificações por E-mail: {(value ? "Ativadas" : "Desativadas")}");
                }
            }
        }

        public string SmtpServer
        {
            get => _smtpServer;
            set
            {
                if (SetProperty(ref _smtpServer, value))
                {
                    _ = SaveSettingSafeAsync("SmtpServer", value?.Trim() ?? string.Empty);
                }
            }
        }

        public int SmtpPort
        {
            get => _smtpPort;
            set
            {
                int safePort = value is > 0 and <= 65535 ? value : 587;
                if (SetProperty(ref _smtpPort, safePort))
                {
                    _ = SaveSettingSafeAsync("SmtpPort", safePort.ToString());
                }
            }
        }

        public bool SmtpUseSsl
        {
            get => _smtpUseSsl;
            set
            {
                if (SetProperty(ref _smtpUseSsl, value))
                {
                    _ = SaveSettingSafeAsync("SmtpUseSsl", value.ToString());
                }
            }
        }

        public bool SmtpRequiresAuth
        {
            get => _smtpRequiresAuth;
            set
            {
                if (SetProperty(ref _smtpRequiresAuth, value))
                {
                    _ = SaveSettingSafeAsync("SmtpRequiresAuth", value.ToString());
                }
            }
        }

        public string SmtpUsername
        {
            get => _smtpUsername;
            set
            {
                if (SetProperty(ref _smtpUsername, value))
                {
                    _ = SaveSettingSafeAsync("SmtpUsername", value?.Trim() ?? string.Empty);
                }
            }
        }

        public string SmtpPassword
        {
            get => _smtpPassword;
            set
            {
                if (SetProperty(ref _smtpPassword, value))
                {
                    _ = SaveSmtpSettingsAsync(silent: true);
                }
            }
        }

        public string SmtpFromEmail
        {
            get => _smtpFromEmail;
            set
            {
                if (SetProperty(ref _smtpFromEmail, value))
                {
                    _ = SaveSettingSafeAsync("SmtpFromEmail", value?.Trim() ?? string.Empty);
                }
            }
        }

        public string SmtpEmail
        {
            get => _smtpEmail;
            set
            {
                if (SetProperty(ref _smtpEmail, value))
                {
                    _ = SaveSettingSafeAsync("SmtpEmail", value?.Trim() ?? string.Empty);
                }
            }
        }

        public bool ShowSmtpPassword
        {
            get => _showSmtpPassword;
            set => SetProperty(ref _showSmtpPassword, value);
        }

        public bool IsTestingEmail
        {
            get => _isTestingEmail;
            set => SetProperty(ref _isTestingEmail, value);
        }

        public string SmtpStatusMessage
        {
            get => _smtpStatusMessage;
            set => SetProperty(ref _smtpStatusMessage, value);
        }

        public ICommand SaveSmtpCommand { get; }
        public ICommand TestEmailCommand { get; }

        public SettingsViewModel(ISettingsRepository settingsRepo, IEmailNotificationService emailService)
        {
            _settingsRepo = settingsRepo;
            _emailService = emailService;

            SaveSmtpCommand = new RelayCommand(async () => await SaveSmtpSettingsAsync(silent: false));
            TestEmailCommand = new RelayCommand(async () => await TestEmailAsync());

            Task.Run(LoadAllSettingsAsync);
        }

        private async Task LoadAllSettingsAsync()
        {
            try
            {
                string theme = await _settingsRepo.GetSettingAsync("Theme", "Dark");
                string sim = await _settingsRepo.GetSettingAsync("SimulationMode", "True");
                var smtp = await _emailService.LoadSettingsAsync();

                App.Current?.Dispatcher?.Invoke(() =>
                {
                    _isDarkMode = theme == "Dark";
                    _isSimulationMode = !bool.TryParse(sim, out bool parsedSim) || parsedSim;
                    _isEmailEnabled = smtp.IsEnabled;
                    _smtpServer = smtp.Server;
                    _smtpPort = smtp.Port;
                    _smtpUseSsl = smtp.UseSsl;
                    _smtpRequiresAuth = smtp.RequiresAuth;
                    _smtpUsername = smtp.Username;
                    _smtpPassword = smtp.Password;
                    _smtpFromEmail = smtp.FromEmail;
                    _smtpEmail = smtp.ToEmail;

                    OnPropertyChanged(nameof(IsDarkMode));
                    OnPropertyChanged(nameof(IsSimulationMode));
                    OnPropertyChanged(nameof(IsEmailEnabled));
                    OnPropertyChanged(nameof(SmtpServer));
                    OnPropertyChanged(nameof(SmtpPort));
                    OnPropertyChanged(nameof(SmtpUseSsl));
                    OnPropertyChanged(nameof(SmtpRequiresAuth));
                    OnPropertyChanged(nameof(SmtpUsername));
                    OnPropertyChanged(nameof(SmtpPassword));
                    OnPropertyChanged(nameof(SmtpFromEmail));
                    OnPropertyChanged(nameof(SmtpEmail));

                    SmtpPasswordLoaded?.Invoke(_smtpPassword);
                    ThemeManager.SwitchTheme(_isDarkMode);
                });
            }
            catch (Exception ex)
            {
                LogHelper.AppendLog($"[ERROR] Falha ao carregar definições: {ex.Message}");
            }
        }

        private SmtpSettings BuildCurrentSmtpSettings()
        {
            return new SmtpSettings
            {
                IsEnabled = IsEmailEnabled,
                Server = SmtpServer?.Trim() ?? string.Empty,
                Port = SmtpPort,
                UseSsl = SmtpUseSsl,
                RequiresAuth = SmtpRequiresAuth,
                Username = SmtpUsername?.Trim() ?? string.Empty,
                Password = SmtpPassword ?? string.Empty,
                FromEmail = SmtpFromEmail?.Trim() ?? string.Empty,
                ToEmail = SmtpEmail?.Trim() ?? string.Empty
            };
        }

        private async Task SaveSmtpSettingsAsync(bool silent)
        {
            try
            {
                var smtp = BuildCurrentSmtpSettings();
                await _emailService.SaveSettingsAsync(smtp);

                if (!silent)
                {
                    SmtpStatusMessage = "Configurações SMTP guardadas com sucesso.";
                    LogHelper.AppendLog($"[SMTP] Configurações SMTP guardadas (Servidor: {smtp.Server}:{smtp.Port}, SSL: {smtp.UseSsl}, Utilizador: {smtp.Username}, Destino: {smtp.ToEmail}).");
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    SmtpStatusMessage = $"Erro ao guardar SMTP: {ex.Message}";
                }
                LogHelper.AppendLog($"[ERROR] Erro ao guardar definições SMTP: {ex.Message}");
            }
        }

        private async Task TestEmailAsync()
        {
            if (IsTestingEmail) return;

            IsTestingEmail = true;
            SmtpStatusMessage = "A enviar e-mail de teste...";

            try
            {
                var smtp = BuildCurrentSmtpSettings();
                await _emailService.SaveSettingsAsync(smtp);

                string subject = "[Rotina Clone] Teste de Notificação por E-mail";
                string body =
                    "Este é um e-mail de teste enviado pelo Rotina Clone Enterprise Edition.\r\n\r\n" +
                    $"Data/Hora: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n" +
                    $"Computador: {Environment.MachineName}\r\n" +
                    $"Servidor SMTP: {smtp.Server}:{smtp.Port} (SSL/TLS: {(smtp.UseSsl ? "Sim" : "Não")})\r\n" +
                    "A configuração de notificações por e-mail está a funcionar corretamente.";

                LogHelper.AppendLog($"[SMTP] A testar envio para {smtp.ToEmail} via {smtp.Server}:{smtp.Port} (Utilizador: {smtp.Username})...");
                var result = await _emailService.SendEmailAsync(smtp, subject, body);

                SmtpStatusMessage = result.Success
                    ? $"✓ {result.Message}"
                    : $"✗ {result.Message}";

                LogHelper.AppendLog(result.Success
                    ? $"[SMTP] [SUCCESS] {result.Message}"
                    : $"[SMTP] [ERROR] {result.Message}");
            }
            catch (Exception ex)
            {
                SmtpStatusMessage = $"✗ Erro inesperado: {ex.Message}";
                LogHelper.AppendLog($"[SMTP] [ERROR] Exceção no teste SMTP: {ex.Message}");
            }
            finally
            {
                IsTestingEmail = false;
            }
        }

        private async Task SaveSettingSafeAsync(string key, string value)
        {
            try
            {
                await _settingsRepo.SaveSettingAsync(key, value);
            }
            catch (Exception ex)
            {
                LogHelper.AppendLog($"[ERROR] Falha ao guardar definição '{key}': {ex.Message}");
            }
        }
    }
}
