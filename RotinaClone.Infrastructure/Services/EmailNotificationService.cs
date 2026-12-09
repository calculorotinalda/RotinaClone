using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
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
            string authStr = await _settingsRepo.GetSettingAsync("SmtpRequiresAuth", "True");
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
                RequiresAuth = !bool.TryParse(authStr, out bool auth) || auth,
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
            await _settingsRepo.SaveSettingAsync("SmtpRequiresAuth", settings.RequiresAuth.ToString());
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
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;

                // Port 465 uses Implicit SSL/TLS from the first byte (System.Net.Mail.SmtpClient only supports STARTTLS!)
                if (settings.Port == 465 && settings.UseSsl)
                {
                    await SendImplicitSslAsync(settings, subject, body);
                    return (true, $"E-mail enviado com sucesso (SSL/465) para {settings.ToEmail.Trim()}.");
                }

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

                foreach (var recipient in ParseRecipients(toAddress))
                {
                    message.To.Add(recipient);
                }

                using var client = new SmtpClient(settings.Server.Trim(), settings.Port)
                {
                    EnableSsl = settings.UseSsl,
                    DeliveryMethod = SmtpDeliveryMethod.Network,
                    UseDefaultCredentials = false,
                    Timeout = 20000
                };

                if (settings.RequiresAuth && !string.IsNullOrWhiteSpace(settings.Username))
                {
                    client.Credentials = new NetworkCredential(settings.Username.Trim(), settings.Password ?? string.Empty);
                }

                await client.SendMailAsync(message);
                return (true, $"E-mail enviado com sucesso para {toAddress}.");
            }
            catch (SmtpException ex)
            {
                return (false, FormatFriendlySmtpError(ex.Message, ex.StatusCode.ToString()));
            }
            catch (Exception ex)
            {
                return (false, FormatFriendlySmtpError(ex.Message, null));
            }
        }

        /// <summary>
        /// Native Implicit SSL/TLS (port 465) SMTP sender for servers that do not use STARTTLS on 587.
        /// </summary>
        private static async Task SendImplicitSslAsync(SmtpSettings settings, string subject, string body)
        {
            string host = settings.Server.Trim();
            string fromAddress = settings.EffectiveFromEmail;
            var recipients = ParseRecipients(settings.ToEmail);

            using var tcp = new TcpClient { SendTimeout = 20000, ReceiveTimeout = 20000 };
            await tcp.ConnectAsync(host, settings.Port);

            using var ssl = new SslStream(tcp.GetStream(), false);
            await ssl.AuthenticateAsClientAsync(host, null, SslProtocols.Tls12 | SslProtocols.Tls13, false);

            using var reader = new StreamReader(ssl, Encoding.ASCII, false, 1024, leaveOpen: true);
            using var writer = new StreamWriter(ssl, Encoding.ASCII, 1024, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

            await ExpectSmtpCodeAsync(reader, 220);
            await writer.WriteLineAsync($"EHLO {Environment.MachineName}");
            await ExpectSmtpCodeAsync(reader, 250);

            if (settings.RequiresAuth)
            {
                await writer.WriteLineAsync("AUTH LOGIN");
                await ExpectSmtpCodeAsync(reader, 334);
                await writer.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.Username.Trim())));
                await ExpectSmtpCodeAsync(reader, 334);
                await writer.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.Password ?? string.Empty)));
                await ExpectSmtpCodeAsync(reader, 235);
            }

            await writer.WriteLineAsync($"MAIL FROM:<{fromAddress}>");
            await ExpectSmtpCodeAsync(reader, 250);

            foreach (var rcpt in recipients)
            {
                await writer.WriteLineAsync($"RCPT TO:<{rcpt}>");
                await ExpectSmtpCodeAsync(reader, 250, 251);
            }

            await writer.WriteLineAsync("DATA");
            await ExpectSmtpCodeAsync(reader, 354);

            string encodedSubject = $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(subject))}?=";
            string encodedBody = Convert.ToBase64String(Encoding.UTF8.GetBytes(body), Base64FormattingOptions.InsertLineBreaks);
            var rawMsg = new StringBuilder();
            rawMsg.AppendLine($"From: \"Rotina Clone Enterprise\" <{fromAddress}>");
            rawMsg.AppendLine($"To: {string.Join(", ", recipients)}");
            rawMsg.AppendLine($"Subject: {encodedSubject}");
            rawMsg.AppendLine($"Date: {DateTimeOffset.UtcNow:ddd, dd MMM yyyy HH:mm:ss +0000}");
            rawMsg.AppendLine("MIME-Version: 1.0");
            rawMsg.AppendLine("Content-Type: text/plain; charset=utf-8");
            rawMsg.AppendLine("Content-Transfer-Encoding: base64");
            rawMsg.AppendLine();
            rawMsg.AppendLine(encodedBody);
            rawMsg.Append(".");

            await writer.WriteLineAsync(rawMsg.ToString());
            await ExpectSmtpCodeAsync(reader, 250);

            await writer.WriteLineAsync("QUIT");
        }

        private static async Task ExpectSmtpCodeAsync(StreamReader reader, params int[] expectedCodes)
        {
            var fullResponse = new StringBuilder();
            int lastCode = -1;

            while (true)
            {
                string? line = await reader.ReadLineAsync();
                if (line == null)
                {
                    throw new IOException("Ligação fechada inesperadamente pelo servidor SMTP.");
                }

                fullResponse.AppendLine(line);
                if (line.Length >= 3 && int.TryParse(line.Substring(0, 3), out int code))
                {
                    lastCode = code;
                    // Multi-line SMTP replies have '-' after the 3-digit code; final line has ' ' or end of line
                    if (line.Length == 3 || line[3] == ' ')
                    {
                        break;
                    }
                }
                else
                {
                    break;
                }
            }

            if (!expectedCodes.Contains(lastCode))
            {
                throw new InvalidOperationException(fullResponse.ToString().Trim());
            }
        }

        private static string[] ParseRecipients(string toEmail)
        {
            return toEmail
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(r => r.Trim())
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .ToArray();
        }

        public static string FormatFriendlySmtpError(string rawMessage, string? statusCode)
        {
            if (rawMessage.Contains("SmtpClientAuthentication is disabled", StringComparison.OrdinalIgnoreCase) ||
                rawMessage.Contains("5.7.139", StringComparison.OrdinalIgnoreCase))
            {
                return "O Microsoft 365 bloqueou o envio: SMTP AUTH está desativado neste domínio/conta (erro 535 5.7.139). " +
                       "Solução: no Centro de Administração do Microsoft 365 (admin.microsoft.com) → Utilizadores ativos → conta → Correio → Gerir aplicações de e-mail, ative 'SMTP autenticado' (ou utilize Direct Send na porta 25 sem autenticação / outro servidor SMTP).";
            }

            if (rawMessage.Contains("5.7.9", StringComparison.OrdinalIgnoreCase) ||
                rawMessage.Contains("Application-specific password", StringComparison.OrdinalIgnoreCase))
            {
                return "A conta exige uma Palavra-passe de Aplicação (2FA/MFA ativo). Crie uma App Password nas definições de segurança da sua conta de e-mail e utilize-a no campo Palavra-passe SMTP.";
            }

            if (rawMessage.Contains("535", StringComparison.OrdinalIgnoreCase) ||
                rawMessage.Contains("Authentication", StringComparison.OrdinalIgnoreCase))
            {
                return $"Autenticação SMTP recusada pelo servidor. Verifique o Utilizador e a Palavra-passe (ou App Password se tiver 2FA ativo). Detalhe: {rawMessage}";
            }

            return string.IsNullOrEmpty(statusCode)
                ? $"Falha ao enviar e-mail: {rawMessage}"
                : $"Erro SMTP ({statusCode}): {rawMessage}";
        }

        public static string ValidateSettings(SmtpSettings settings)
        {
            if (settings == null)
                return "Configuração SMTP inválida.";
            if (string.IsNullOrWhiteSpace(settings.Server))
                return "Indique o servidor SMTP (ex.: smtp.office365.com, smtp.gmail.com ou mail.seudominio.com).";
            if (settings.Port <= 0 || settings.Port > 65535)
                return "A porta SMTP deve estar entre 1 e 65535 (ex.: 587, 465 ou 25).";
            if (settings.RequiresAuth)
            {
                if (string.IsNullOrWhiteSpace(settings.Username))
                    return "Indique o utilizador SMTP para autenticação (ou desative a autenticação para Direct Send / Relay).";
                if (string.IsNullOrWhiteSpace(settings.Password))
                    return "Indique a palavra-passe SMTP.";
            }
            if (string.IsNullOrWhiteSpace(settings.EffectiveFromEmail) || !settings.EffectiveFromEmail.Contains('@'))
                return "Indique um e-mail de remetente válido.";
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
