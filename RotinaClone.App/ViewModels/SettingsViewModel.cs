using System;
using System.Threading.Tasks;
using System.Windows.Input;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Domain.Models;
using RotinaClone.App.Helpers;
using RotinaClone.Infrastructure.Services;

namespace RotinaClone.App.ViewModels
{
    public class SettingsViewModel : ViewModelBase
    {
        private readonly ISettingsRepository _settingsRepo;
        private readonly IEmailNotificationService _emailService;

        private bool _isDarkMode = true;
        private bool _isSimulationMode = true;
        private bool _isEmailEnabled = false;
        private string _smtpAuthMode = SmtpSettings.AuthModeBasic;

        // Standard SMTP fields
        private string _smtpServer = string.Empty;
        private int _smtpPort = 587;
        private bool _smtpUseSsl = true;
        private string _smtpUsername = string.Empty;
        private string _smtpPassword = string.Empty;
        private string _smtpFromEmail = string.Empty;
        private string _smtpEmail = string.Empty;
        private bool _showSmtpPassword = false;

        // Microsoft 365 OAuth2 fields
        private string _oauthTenantId = "organizations";
        private string _oauthClientId = string.Empty;
        private string _oauthClientSecret = string.Empty;
        private string _oauthRefreshToken = string.Empty;
        private string _oauthConnectedAccount = string.Empty;
        private bool _showOAuthSecret = false;

        private bool _isTestingEmail = false;
        private bool _isSigningInM365 = false;
        private string _smtpStatusMessage = string.Empty;

        public event Action<string>? SmtpPasswordLoaded;
        public event Action<string>? OAuthSecretLoaded;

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

        public string SmtpAuthMode
        {
            get => _smtpAuthMode;
            set
            {
                if (SetProperty(ref _smtpAuthMode, value))
                {
                    OnPropertyChanged(nameof(IsAuthModeBasic));
                    OnPropertyChanged(nameof(IsAuthModeOAuth2));
                    OnPropertyChanged(nameof(IsAuthModeDirectSend));
                    OnPropertyChanged(nameof(IsStandardSmtpMode));
                    _ = SaveSettingSafeAsync("SmtpAuthMode", value);
                }
            }
        }

        public bool IsAuthModeBasic
        {
            get => _smtpAuthMode == SmtpSettings.AuthModeBasic;
            set { if (value) SmtpAuthMode = SmtpSettings.AuthModeBasic; }
        }

        public bool IsAuthModeOAuth2
        {
            get => _smtpAuthMode == SmtpSettings.AuthModeOAuth2M365;
            set { if (value) SmtpAuthMode = SmtpSettings.AuthModeOAuth2M365; }
        }

        public bool IsAuthModeDirectSend
        {
            get => _smtpAuthMode == SmtpSettings.AuthModeNone;
            set
            {
                if (value)
                {
                    SmtpAuthMode = SmtpSettings.AuthModeNone;
                    AutoFillDirectSendIfApplicable();
                }
            }
        }

        public bool IsStandardSmtpMode => _smtpAuthMode != SmtpSettings.AuthModeOAuth2M365;

        public string SmtpServer
        {
            get => _smtpServer;
            set { if (SetProperty(ref _smtpServer, value)) _ = SaveSettingSafeAsync("SmtpServer", value?.Trim() ?? string.Empty); }
        }

        public int SmtpPort
        {
            get => _smtpPort;
            set
            {
                int safePort = value is > 0 and <= 65535 ? value : 587;
                if (SetProperty(ref _smtpPort, safePort)) _ = SaveSettingSafeAsync("SmtpPort", safePort.ToString());
            }
        }

        public bool SmtpUseSsl
        {
            get => _smtpUseSsl;
            set { if (SetProperty(ref _smtpUseSsl, value)) _ = SaveSettingSafeAsync("SmtpUseSsl", value.ToString()); }
        }

        public string SmtpUsername
        {
            get => _smtpUsername;
            set { if (SetProperty(ref _smtpUsername, value)) _ = SaveSettingSafeAsync("SmtpUsername", value?.Trim() ?? string.Empty); }
        }

        public string SmtpPassword
        {
            get => _smtpPassword;
            set { if (SetProperty(ref _smtpPassword, value)) _ = SaveSmtpSettingsAsync(silent: true); }
        }

        public string SmtpFromEmail
        {
            get => _smtpFromEmail;
            set { if (SetProperty(ref _smtpFromEmail, value)) _ = SaveSettingSafeAsync("SmtpFromEmail", value?.Trim() ?? string.Empty); }
        }

        public string SmtpEmail
        {
            get => _smtpEmail;
            set { if (SetProperty(ref _smtpEmail, value)) _ = SaveSettingSafeAsync("SmtpEmail", value?.Trim() ?? string.Empty); }
        }

        public bool ShowSmtpPassword
        {
            get => _showSmtpPassword;
            set => SetProperty(ref _showSmtpPassword, value);
        }

        public string OAuthTenantId
        {
            get => _oauthTenantId;
            set { if (SetProperty(ref _oauthTenantId, value)) _ = SaveSettingSafeAsync("OAuthTenantId", value?.Trim() ?? "organizations"); }
        }

        public string OAuthClientId
        {
            get => _oauthClientId;
            set { if (SetProperty(ref _oauthClientId, value)) _ = SaveSettingSafeAsync("OAuthClientId", value?.Trim() ?? string.Empty); }
        }

        public string OAuthClientSecret
        {
            get => _oauthClientSecret;
            set { if (SetProperty(ref _oauthClientSecret, value)) _ = SaveSmtpSettingsAsync(silent: true); }
        }

        public string OAuthConnectedAccount
        {
            get => _oauthConnectedAccount;
            set
            {
                if (SetProperty(ref _oauthConnectedAccount, value))
                {
                    OnPropertyChanged(nameof(OAuthConnectionStatusText));
                }
            }
        }

        public string OAuthConnectionStatusText =>
            !string.IsNullOrWhiteSpace(_oauthRefreshToken)
                ? $"✓ Conta Microsoft 365 ligada: {(string.IsNullOrWhiteSpace(_oauthConnectedAccount) ? "(autenticada)" : _oauthConnectedAccount)}"
                : "Nenhuma sessão Microsoft 365 iniciada (clique em 'Iniciar Sessão Microsoft 365' ou preencha Client Secret).";

        public bool ShowOAuthSecret
        {
            get => _showOAuthSecret;
            set => SetProperty(ref _showOAuthSecret, value);
        }

        public bool IsTestingEmail
        {
            get => _isTestingEmail;
            set => SetProperty(ref _isTestingEmail, value);
        }

        public bool IsSigningInM365
        {
            get => _isSigningInM365;
            set => SetProperty(ref _isSigningInM365, value);
        }

        public string SmtpStatusMessage
        {
            get => _smtpStatusMessage;
            set => SetProperty(ref _smtpStatusMessage, value);
        }

        public ICommand SaveSmtpCommand { get; }
        public ICommand TestEmailCommand { get; }
        public ICommand SignInMicrosoft365Command { get; }
        public ICommand AutoFillDirectSendCommand { get; }

        public SettingsViewModel(ISettingsRepository settingsRepo, IEmailNotificationService emailService)
        {
            _settingsRepo = settingsRepo;
            _emailService = emailService;

            SaveSmtpCommand = new RelayCommand(async () => await SaveSmtpSettingsAsync(silent: false));
            TestEmailCommand = new RelayCommand(async () => await TestEmailAsync());
            SignInMicrosoft365Command = new RelayCommand(async () => await SignInMicrosoft365Async());
            AutoFillDirectSendCommand = new RelayCommand(AutoFillDirectSendIfApplicable);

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
                    _smtpAuthMode = smtp.AuthMode;
                    _smtpServer = smtp.Server;
                    _smtpPort = smtp.Port;
                    _smtpUseSsl = smtp.UseSsl;
                    _smtpUsername = smtp.Username;
                    _smtpPassword = smtp.Password;
                    _smtpFromEmail = smtp.FromEmail;
                    _smtpEmail = smtp.ToEmail;
                    _oauthTenantId = smtp.OAuthTenantId;
                    _oauthClientId = smtp.OAuthClientId;
                    _oauthClientSecret = smtp.OAuthClientSecret;
                    _oauthRefreshToken = smtp.OAuthRefreshToken;
                    _oauthConnectedAccount = smtp.OAuthConnectedAccount;

                    OnPropertyChanged(nameof(IsDarkMode));
                    OnPropertyChanged(nameof(IsSimulationMode));
                    OnPropertyChanged(nameof(IsEmailEnabled));
                    OnPropertyChanged(nameof(SmtpAuthMode));
                    OnPropertyChanged(nameof(IsAuthModeBasic));
                    OnPropertyChanged(nameof(IsAuthModeOAuth2));
                    OnPropertyChanged(nameof(IsAuthModeDirectSend));
                    OnPropertyChanged(nameof(IsStandardSmtpMode));
                    OnPropertyChanged(nameof(SmtpServer));
                    OnPropertyChanged(nameof(SmtpPort));
                    OnPropertyChanged(nameof(SmtpUseSsl));
                    OnPropertyChanged(nameof(SmtpUsername));
                    OnPropertyChanged(nameof(SmtpPassword));
                    OnPropertyChanged(nameof(SmtpFromEmail));
                    OnPropertyChanged(nameof(SmtpEmail));
                    OnPropertyChanged(nameof(OAuthTenantId));
                    OnPropertyChanged(nameof(OAuthClientId));
                    OnPropertyChanged(nameof(OAuthClientSecret));
                    OnPropertyChanged(nameof(OAuthConnectedAccount));
                    OnPropertyChanged(nameof(OAuthConnectionStatusText));

                    SmtpPasswordLoaded?.Invoke(_smtpPassword);
                    OAuthSecretLoaded?.Invoke(_oauthClientSecret);
                    ThemeManager.SwitchTheme(_isDarkMode);
                });
            }
            catch (Exception ex)
            {
                LogHelper.AppendLog($"[ERROR] Falha ao carregar definições: {ex.Message}");
            }
        }

        private void AutoFillDirectSendIfApplicable()
        {
            string sourceEmail = !string.IsNullOrWhiteSpace(SmtpFromEmail) ? SmtpFromEmail : (!string.IsNullOrWhiteSpace(SmtpEmail) ? SmtpEmail : SmtpUsername);
            string host = EmailNotificationService.BuildDirectSendHostFromEmail(sourceEmail);
            if (!string.IsNullOrWhiteSpace(host))
            {
                SmtpServer = host;
                SmtpPort = 25;
                SmtpUseSsl = true;
                if (string.IsNullOrWhiteSpace(SmtpFromEmail) && !string.IsNullOrWhiteSpace(sourceEmail))
                {
                    SmtpFromEmail = sourceEmail;
                }
                SmtpStatusMessage = $"Direct Send configurado para {host}:25 (TLS, sem autenticação).";
            }
        }

        private SmtpSettings BuildCurrentSmtpSettings()
        {
            return new SmtpSettings
            {
                IsEnabled = IsEmailEnabled,
                AuthMode = SmtpAuthMode,
                Server = SmtpServer?.Trim() ?? string.Empty,
                Port = SmtpPort,
                UseSsl = SmtpUseSsl,
                RequiresAuth = SmtpAuthMode == SmtpSettings.AuthModeBasic,
                Username = SmtpUsername?.Trim() ?? string.Empty,
                Password = SmtpPassword ?? string.Empty,
                FromEmail = SmtpFromEmail?.Trim() ?? string.Empty,
                ToEmail = SmtpEmail?.Trim() ?? string.Empty,
                OAuthTenantId = string.IsNullOrWhiteSpace(OAuthTenantId) ? "organizations" : OAuthTenantId.Trim(),
                OAuthClientId = OAuthClientId?.Trim() ?? string.Empty,
                OAuthClientSecret = OAuthClientSecret ?? string.Empty,
                OAuthRefreshToken = _oauthRefreshToken,
                OAuthConnectedAccount = OAuthConnectedAccount?.Trim() ?? string.Empty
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
                    SmtpStatusMessage = "✓ Configurações de e-mail guardadas com sucesso.";
                    LogHelper.AppendLog($"[SMTP] Configurações guardadas (Modo: {smtp.AuthMode}, Destino: {smtp.ToEmail}).");
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    SmtpStatusMessage = $"✗ Erro ao guardar definições: {ex.Message}";
                }
                LogHelper.AppendLog($"[ERROR] Erro ao guardar definições de e-mail: {ex.Message}");
            }
        }

        private async Task SignInMicrosoft365Async()
        {
            if (IsSigningInM365) return;

            IsSigningInM365 = true;
            SmtpStatusMessage = "A abrir navegador para iniciar sessão na conta Microsoft 365 (OAuth2)...";
            LogHelper.AppendLog("[SMTP/OAuth2] Iniciando autenticação interativa Microsoft 365...");

            try
            {
                var smtp = BuildCurrentSmtpSettings();
                var result = await _emailService.SignInMicrosoft365Async(smtp);

                if (result.Success)
                {
                    _oauthRefreshToken = result.RefreshToken;
                    OAuthConnectedAccount = result.ConnectedAccount;
                    if (string.IsNullOrWhiteSpace(SmtpFromEmail) && !string.IsNullOrWhiteSpace(result.ConnectedAccount))
                    {
                        SmtpFromEmail = result.ConnectedAccount;
                    }
                    OnPropertyChanged(nameof(OAuthConnectionStatusText));
                    SmtpStatusMessage = $"✓ {result.Message}";
                    LogHelper.AppendLog($"[SMTP/OAuth2] [SUCCESS] {result.Message}");
                }
                else
                {
                    SmtpStatusMessage = $"✗ {result.Message}";
                    LogHelper.AppendLog($"[SMTP/OAuth2] [ERROR] {result.Message}");
                }
            }
            catch (Exception ex)
            {
                SmtpStatusMessage = $"✗ Erro no login Microsoft 365: {ex.Message}";
                LogHelper.AppendLog($"[SMTP/OAuth2] [ERROR] {ex.Message}");
            }
            finally
            {
                IsSigningInM365 = false;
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
                    $"Método de Envio: {smtp.AuthMode}\r\n" +
                    "A configuração de notificações por e-mail está a funcionar corretamente.";

                LogHelper.AppendLog($"[SMTP] A testar envio ({smtp.AuthMode}) para {smtp.ToEmail}...");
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
                LogHelper.AppendLog($"[SMTP] [ERROR] Exceção no teste de e-mail: {ex.Message}");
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
