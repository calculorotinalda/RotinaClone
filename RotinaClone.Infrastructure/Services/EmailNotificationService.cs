using System;
using System.Net;
using System.Net.Mail;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Domain.Models;

namespace RotinaClone.Infrastructure.Services
{
    public class EmailNotificationService : IEmailNotificationService
    {
        private const string DpapiPrefix = "DPAPI:";
        private readonly ISettingsRepository _settingsRepo;

        public EmailNotificationService(ISettingsRepository settingsRepo)
        {
            _settingsRepo = settingsRepo;
        }

        public async Task<SmtpSettings> LoadSettingsAsync()
        {
            string enabledStr = await _settingsRepo.GetSettingAsync("EmailEnabled", "False");
            string server = await _settingsRepo.GetSettingAsync("SmtpServer", "");
            string portStr = await _settingsRepo.GetSettingAsync("SmtpPort", "587");
            string sslStr = await _settingsRepo.GetSettingAsync("SmtpUseSsl", "True");
            string user = await _settingsRepo.GetSettingAsync("SmtpUsername", "");
            string rawPass = await _settingsRepo.GetSettingAsync("SmtpPassword", "");
            string fromEmail = await _settingsRepo.GetSettingAsync("SmtpFromEmail", "");
            string toEmail = await _settingsRepo.GetSettingAsync("SmtpEmail", "");

            return new SmtpSettings
            {
                IsEnabled = bool.TryParse(enabledStr, out bool en) && en,
                Server = server,
                Port = int.TryParse(portStr, out int p) && p > 0 && p <= 65535 ? p : 587,
                UseSsl = !bool.TryParse(sslStr, out bool ssl) || ssl,
                Username = user,
                Password = UnprotectSecret(rawPass),
                FromEmail = fromEmail,
                ToEmail = toEmail
            };
        }

        public async Task SaveSettingsAsync(SmtpSettings settings)
        {
            await _settingsRepo.SaveSettingAsync("EmailEnabled", settings.IsEnabled.ToString());
            await _settingsRepo.SaveSettingAsync("SmtpServer", settings.Server?.Trim() ?? string.Empty);
            await _settingsRepo.SaveSettingAsync("SmtpPort", settings.Port.ToString());
            await _settingsRepo.SaveSettingAsync("SmtpUseSsl", settings.UseSsl.ToString());
            await _settingsRepo.SaveSettingAsync("SmtpUsername", settings.Username?.Trim() ?? string.Empty);
            await _settingsRepo.SaveSettingAsync("SmtpPassword", ProtectSecret(settings.Password ?? string.Empty));
            await _settingsRepo.SaveSettingAsync("SmtpFromEmail", settings.FromEmail?.Trim() ?? string.Empty);
            await _settingsRepo.SaveSettingAsync("SmtpEmail", settings.ToEmail?.Trim() ?? string.Empty);
        }

        public async Task<(bool Success, string Message)> SendNotificationIfEnabledAsync(string subject, string body)
        {
            var settings = await LoadSettingsAsync();
            if (!settings.IsEnabled)
            {
                return (false, "Notificações por e-mail desativadas.");
            }

            return await SendEmailAsync(settings, subject, body);
        }

        public async Task<(bool Success, string Message)> SendEmailAsync(SmtpSettings settings, string subject, string body)
        {
            var validationError = ValidateSettings(settings);
            if (!string.IsNullOrEmpty(validationError))
            {
                return (false, validationError);
            }

            try
            {
                string fromAddress = settings.EffectiveFromEmail;
                string toAddress = settings.ToEmail.Trim();

                using var message = new MailMessage
                {
                    From = new MailAddress(fromAddress, "Rotina Clone Enterprise"),
                    Subject = subject,
                    Body = body,
                    IsBodyHtml = false,
                    BodyEncoding = Encoding.UTF8,
                    SubjectEncoding = Encoding.UTF8
                };

                // Support multiple destination addresses separated by comma or semicolon
                foreach (var recipient in toAddress.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = recipient.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        message.To.Add(trimmed);
                    }
                }

                using var client = new SmtpClient(settings.Server.Trim(), settings.Port)
                {
                    EnableSsl = settings.UseSsl,
                    DeliveryMethod = SmtpDeliveryMethod.Network,
                    UseDefaultCredentials = false,
                    Timeout = 20000
                };

                if (!string.IsNullOrWhiteSpace(settings.Username))
                {
                    client.Credentials = new NetworkCredential(settings.Username.Trim(), settings.Password ?? string.Empty);
                }

                await client.SendMailAsync(message);
                return (true, $"E-mail enviado com sucesso para {toAddress}.");
            }
            catch (SmtpException ex)
            {
                return (false, $"Erro SMTP ({ex.StatusCode}): {ex.Message}");
            }
            catch (Exception ex)
            {
                return (false, $"Falha ao enviar e-mail: {ex.Message}");
            }
        }

        public static string ValidateSettings(SmtpSettings settings)
        {
            if (settings == null)
                return "Configuração SMTP inválida.";
            if (string.IsNullOrWhiteSpace(settings.Server))
                return "Indique o servidor SMTP (ex.: smtp.gmail.com ou mail.seudominio.com).";
            if (settings.Port <= 0 || settings.Port > 65535)
                return "A porta SMTP deve estar entre 1 e 65535 (ex.: 587 ou 465).";
            if (string.IsNullOrWhiteSpace(settings.Username))
                return "Indique o utilizador SMTP para autenticação.";
            if (string.IsNullOrWhiteSpace(settings.Password))
                return "Indique a palavra-passe SMTP.";
            if (string.IsNullOrWhiteSpace(settings.EffectiveFromEmail) || !settings.EffectiveFromEmail.Contains('@'))
                return "Indique um e-mail de remetente válido (ou use um e-mail no campo Utilizador SMTP).";
            if (string.IsNullOrWhiteSpace(settings.ToEmail) || !settings.ToEmail.Contains('@'))
                return "Indique um e-mail de destino válido.";

            return string.Empty;
        }

        public static string ProtectSecret(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return string.Empty;

            try
            {
                byte[] inputBytes = Encoding.UTF8.GetBytes(plainText);
                var dataIn = new DATA_BLOB
                {
                    cbData = inputBytes.Length,
                    pbData = Marshal.AllocHGlobal(inputBytes.Length)
                };
                Marshal.Copy(inputBytes, 0, dataIn.pbData, inputBytes.Length);

                var dataOut = new DATA_BLOB();
                try
                {
                    if (CryptProtectData(ref dataIn, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref dataOut))
                    {
                        byte[] encrypted = new byte[dataOut.cbData];
                        Marshal.Copy(dataOut.pbData, encrypted, 0, dataOut.cbData);
                        return DpapiPrefix + Convert.ToBase64String(encrypted);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(dataIn.pbData);
                    if (dataOut.pbData != IntPtr.Zero)
                        LocalFree(dataOut.pbData);
                }
            }
            catch
            {
                // Fallback if DPAPI unavailable
            }

            return plainText;
        }

        public static string UnprotectSecret(string storedValue)
        {
            if (string.IsNullOrEmpty(storedValue))
                return string.Empty;

            if (!storedValue.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                return storedValue;

            try
            {
                byte[] encrypted = Convert.FromBase64String(storedValue.Substring(DpapiPrefix.Length));
                var dataIn = new DATA_BLOB
                {
                    cbData = encrypted.Length,
                    pbData = Marshal.AllocHGlobal(encrypted.Length)
                };
                Marshal.Copy(encrypted, 0, dataIn.pbData, encrypted.Length);

                var dataOut = new DATA_BLOB();
                try
                {
                    if (CryptUnprotectData(ref dataIn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref dataOut))
                    {
                        byte[] decrypted = new byte[dataOut.cbData];
                        Marshal.Copy(dataOut.pbData, decrypted, 0, dataOut.cbData);
                        return Encoding.UTF8.GetString(decrypted);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(dataIn.pbData);
                    if (dataOut.pbData != IntPtr.Zero)
                        LocalFree(dataOut.pbData);
                }
            }
            catch
            {
                return string.Empty;
            }

            return string.Empty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string? szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            ref DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            ref DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);
    }
}
