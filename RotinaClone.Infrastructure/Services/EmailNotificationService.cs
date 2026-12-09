using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RotinaClone.Domain.Interfaces;
using RotinaClone.Domain.Models;

namespace RotinaClone.Infrastructure.Services
{
    public class EmailNotificationService : IEmailNotificationService
    {
        private const string DpapiPrefix = "DPAPI:";
        private static readonly HttpClient SharedHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly ISettingsRepository _settingsRepo;

        public EmailNotificationService(ISettingsRepository settingsRepo)
        {
            _settingsRepo = settingsRepo;
        }

        public async Task<SmtpSettings> LoadSettingsAsync()
        {
            string enabledStr = await _settingsRepo.GetSettingAsync("EmailEnabled", "False");
            string authMode = await _settingsRepo.GetSettingAsync("SmtpAuthMode", SmtpSettings.AuthModeBasic);
            string server = await _settingsRepo.GetSettingAsync("SmtpServer", "");
            string portStr = await _settingsRepo.GetSettingAsync("SmtpPort", "587");
            string sslStr = await _settingsRepo.GetSettingAsync("SmtpUseSsl", "True");
            string authStr = await _settingsRepo.GetSettingAsync("SmtpRequiresAuth", "True");
            string user = await _settingsRepo.GetSettingAsync("SmtpUsername", "");
            string rawPass = await _settingsRepo.GetSettingAsync("SmtpPassword", "");
            string fromEmail = await _settingsRepo.GetSettingAsync("SmtpFromEmail", "");
            string toEmail = await _settingsRepo.GetSettingAsync("SmtpEmail", "");

            string tenantId = await _settingsRepo.GetSettingAsync("OAuthTenantId", "organizations");
            string clientId = await _settingsRepo.GetSettingAsync("OAuthClientId", "");
            string rawSecret = await _settingsRepo.GetSettingAsync("OAuthClientSecret", "");
            string rawRefresh = await _settingsRepo.GetSettingAsync("OAuthRefreshToken", "");
            string connectedAcc = await _settingsRepo.GetSettingAsync("OAuthConnectedAccount", "");

            bool requiresAuth = !bool.TryParse(authStr, out bool auth) || auth;
            if (authMode != SmtpSettings.AuthModeOAuth2M365 &&
                authMode != SmtpSettings.AuthModeNone &&
                authMode != SmtpSettings.AuthModeBasic)
            {
                authMode = requiresAuth ? SmtpSettings.AuthModeBasic : SmtpSettings.AuthModeNone;
            }

            return new SmtpSettings
            {
                IsEnabled = bool.TryParse(enabledStr, out bool en) && en,
                AuthMode = authMode,
                Server = server,
                Port = int.TryParse(portStr, out int p) && p > 0 && p <= 65535 ? p : 587,
                UseSsl = !bool.TryParse(sslStr, out bool ssl) || ssl,
                RequiresAuth = authMode == SmtpSettings.AuthModeBasic,
                Username = user,
                Password = UnprotectSecret(rawPass),
                FromEmail = fromEmail,
                ToEmail = toEmail,
                OAuthTenantId = string.IsNullOrWhiteSpace(tenantId) ? "organizations" : tenantId,
                OAuthClientId = clientId,
                OAuthClientSecret = UnprotectSecret(rawSecret),
                OAuthRefreshToken = UnprotectSecret(rawRefresh),
                OAuthConnectedAccount = connectedAcc
            };
        }

        public async Task SaveSettingsAsync(SmtpSettings settings)
        {
            await _settingsRepo.SaveSettingAsync("EmailEnabled", settings.IsEnabled.ToString());
            await _settingsRepo.SaveSettingAsync("SmtpAuthMode", settings.AuthMode ?? SmtpSettings.AuthModeBasic);
            await _settingsRepo.SaveSettingAsync("SmtpServer", settings.Server?.Trim() ?? string.Empty);
            await _settingsRepo.SaveSettingAsync("SmtpPort", settings.Port.ToString());
            await _settingsRepo.SaveSettingAsync("SmtpUseSsl", settings.UseSsl.ToString());
            await _settingsRepo.SaveSettingAsync("SmtpRequiresAuth", (settings.AuthMode == SmtpSettings.AuthModeBasic && settings.RequiresAuth).ToString());
            await _settingsRepo.SaveSettingAsync("SmtpUsername", settings.Username?.Trim() ?? string.Empty);
            await _settingsRepo.SaveSettingAsync("SmtpPassword", ProtectSecret(settings.Password ?? string.Empty));
            await _settingsRepo.SaveSettingAsync("SmtpFromEmail", settings.FromEmail?.Trim() ?? string.Empty);
            await _settingsRepo.SaveSettingAsync("SmtpEmail", settings.ToEmail?.Trim() ?? string.Empty);

            await _settingsRepo.SaveSettingAsync("OAuthTenantId", string.IsNullOrWhiteSpace(settings.OAuthTenantId) ? "organizations" : settings.OAuthTenantId.Trim());
            await _settingsRepo.SaveSettingAsync("OAuthClientId", settings.OAuthClientId?.Trim() ?? string.Empty);
            await _settingsRepo.SaveSettingAsync("OAuthClientSecret", ProtectSecret(settings.OAuthClientSecret ?? string.Empty));
            await _settingsRepo.SaveSettingAsync("OAuthRefreshToken", ProtectSecret(settings.OAuthRefreshToken ?? string.Empty));
            await _settingsRepo.SaveSettingAsync("OAuthConnectedAccount", settings.OAuthConnectedAccount?.Trim() ?? string.Empty);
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

            if (settings.AuthMode == SmtpSettings.AuthModeOAuth2M365)
            {
                return await SendViaMicrosoftGraphOAuth2Async(settings, subject, body);
            }

            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;

                bool useAuth = settings.AuthMode == SmtpSettings.AuthModeBasic && settings.RequiresAuth;

                // Port 465 uses Implicit SSL/TLS from the first byte (System.Net.Mail.SmtpClient only supports STARTTLS!)
                if (settings.Port == 465 && settings.UseSsl)
                {
                    await SendImplicitSslAsync(settings, useAuth, subject, body);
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

                if (useAuth && !string.IsNullOrWhiteSpace(settings.Username))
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
        /// Interactive Microsoft 365 OAuth2 PKCE Sign-In (opens system browser, captures code on localhost,
        /// stores refresh token encrypted with DPAPI). Works even when SMTP AUTH is disabled and MFA is enabled!
        /// </summary>
        public async Task<(bool Success, string Message, string ConnectedAccount, string RefreshToken)> SignInMicrosoft365Async(
            SmtpSettings settings,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(settings.OAuthClientId))
            {
                return (false, "Indique primeiro o Client ID (ID da Aplicação) registado no Microsoft Entra ID (Azure).", string.Empty, string.Empty);
            }

            string tenant = string.IsNullOrWhiteSpace(settings.OAuthTenantId) ? "organizations" : settings.OAuthTenantId.Trim();
            string clientId = settings.OAuthClientId.Trim();

            int port = GetFreeLoopbackPort();
            string redirectUri = $"http://localhost:{port}/";
            string codeVerifier = GeneratePkceVerifier();
            string codeChallenge = ComputePkceChallenge(codeVerifier);
            string state = Guid.NewGuid().ToString("N");
            string scopes = "offline_access https://graph.microsoft.com/Mail.Send https://graph.microsoft.com/User.Read";

            string authUrl =
                $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/authorize" +
                $"?client_id={Uri.EscapeDataString(clientId)}" +
                $"&response_type=code" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                $"&response_mode=query" +
                $"&scope={Uri.EscapeDataString(scopes)}" +
                $"&state={Uri.EscapeDataString(state)}" +
                $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
                $"&code_challenge_method=S256" +
                $"&prompt=select_account";

            using var listener = new HttpListener();
            listener.Prefixes.Add(redirectUri);

            try
            {
                listener.Start();
            }
            catch (Exception ex)
            {
                return (false, $"Não foi possível abrir porta local para autenticação OAuth2: {ex.Message}", string.Empty, string.Empty);
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = authUrl, UseShellExecute = true });

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

                var getContextTask = listener.GetContextAsync();
                var completed = await Task.WhenAny(getContextTask, Task.Delay(Timeout.Infinite, timeoutCts.Token));
                if (completed != getContextTask)
                {
                    return (false, "Tempo limite excedido (3 min) à espera do login Microsoft 365 no navegador.", string.Empty, string.Empty);
                }

                var context = await getContextTask;
                var query = context.Request.QueryString;
                string? code = query["code"];
                string? returnedState = query["state"];
                string? error = query["error"];
                string? errorDesc = query["error_description"];

                string htmlResponse = string.IsNullOrEmpty(error) && !string.IsNullOrEmpty(code)
                    ? "<html><body style='font-family:Segoe UI;background:#081B33;color:#fff;text-align:center;padding:60px;'><h2>✓ Autenticação Microsoft 365 concluída!</h2><p>Pode fechar esta janela e voltar ao Rotina Clone.</p></body></html>"
                    : $"<html><body style='font-family:Segoe UI;background:#081B33;color:#fff;text-align:center;padding:60px;'><h2>✗ Erro na autenticação</h2><p>{WebUtility.HtmlEncode(errorDesc ?? error ?? "Cancelado")}</p></body></html>";

                byte[] htmlBytes = Encoding.UTF8.GetBytes(htmlResponse);
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.ContentLength64 = htmlBytes.Length;
                await context.Response.OutputStream.WriteAsync(htmlBytes, 0, htmlBytes.Length);
                context.Response.OutputStream.Close();

                if (!string.IsNullOrEmpty(error))
                {
                    return (false, $"Login Microsoft recusado ({error}): {errorDesc}", string.Empty, string.Empty);
                }

                if (string.IsNullOrEmpty(code) || returnedState != state)
                {
                    return (false, "Resposta OAuth2 inválida ou estado de segurança não correspondente.", string.Empty, string.Empty);
                }

                // Exchange authorization code for access + refresh token
                var tokenUrl = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/token";
                var form = new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirectUri,
                    ["code_verifier"] = codeVerifier,
                    ["scope"] = scopes
                };

                using var tokenResp = await SharedHttpClient.PostAsync(tokenUrl, new FormUrlEncodedContent(form), cancellationToken);
                string tokenJson = await tokenResp.Content.ReadAsStringAsync(cancellationToken);

                if (!tokenResp.IsSuccessStatusCode)
                {
                    return (false, $"Falha ao obter token OAuth2 Microsoft 365: {ExtractOAuthError(tokenJson)}", string.Empty, string.Empty);
                }

                using var doc = JsonDocument.Parse(tokenJson);
                string accessToken = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() ?? string.Empty : string.Empty;
                string refreshToken = doc.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? string.Empty : string.Empty;

                if (string.IsNullOrEmpty(accessToken))
                {
                    return (false, "O Microsoft 365 não devolveu um token de acesso válido.", string.Empty, string.Empty);
                }

                // Fetch signed-in account email via Graph /me
                string connectedEmail = await FetchGraphUserEmailAsync(accessToken);

                settings.OAuthRefreshToken = refreshToken;
                settings.OAuthConnectedAccount = connectedEmail;
                if (string.IsNullOrWhiteSpace(settings.FromEmail) && !string.IsNullOrWhiteSpace(connectedEmail))
                {
                    settings.FromEmail = connectedEmail;
                }
                await SaveSettingsAsync(settings);

                string accountLabel = string.IsNullOrWhiteSpace(connectedEmail) ? "conta Microsoft 365" : connectedEmail;
                return (true, $"Sessão iniciada com sucesso em {accountLabel}! Já pode enviar e-mails por Autenticação Moderna (OAuth2).", connectedEmail, refreshToken);
            }
            catch (Exception ex)
            {
                return (false, $"Erro na autenticação Microsoft 365: {ex.Message}", string.Empty, string.Empty);
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        private async Task<(bool Success, string Message)> SendViaMicrosoftGraphOAuth2Async(SmtpSettings settings, string subject, string body)
        {
            try
            {
                string tenant = string.IsNullOrWhiteSpace(settings.OAuthTenantId) ? "organizations" : settings.OAuthTenantId.Trim();
                string clientId = settings.OAuthClientId.Trim();
                bool isAppOnly = !string.IsNullOrWhiteSpace(settings.OAuthClientSecret);

                string accessToken;
                string graphEndpoint;

                if (isAppOnly)
                {
                    // App-Only flow (client_credentials) - works unattended with Application Mail.Send permission
                    if (tenant.Equals("organizations", StringComparison.OrdinalIgnoreCase) ||
                        tenant.Equals("common", StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, "Para usar Client Secret (modo aplicação), indique o Tenant ID específico do seu domínio Microsoft 365 (ex.: calculorotina.com ou o GUID do Tenant).");
                    }

                    var tokenUrl = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/token";
                    var form = new Dictionary<string, string>
                    {
                        ["client_id"] = clientId,
                        ["client_secret"] = settings.OAuthClientSecret.Trim(),
                        ["grant_type"] = "client_credentials",
                        ["scope"] = "https://graph.microsoft.com/.default"
                    };

                    using var tokenResp = await SharedHttpClient.PostAsync(tokenUrl, new FormUrlEncodedContent(form));
                    string tokenJson = await tokenResp.Content.ReadAsStringAsync();
                    if (!tokenResp.IsSuccessStatusCode)
                    {
                        return (false, $"Falha na autenticação OAuth2 (App-Only): {ExtractOAuthError(tokenJson)}");
                    }

                    using var doc = JsonDocument.Parse(tokenJson);
                    accessToken = doc.RootElement.GetProperty("access_token").GetString() ?? string.Empty;
                    graphEndpoint = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(settings.EffectiveFromEmail)}/sendMail";
                }
                else
                {
                    // Delegated flow using saved Refresh Token from interactive Sign-In
                    if (string.IsNullOrWhiteSpace(settings.OAuthRefreshToken))
                    {
                        return (false, "Clique primeiro em 'Iniciar Sessão Microsoft 365' para autenticar a sua conta com OAuth2.");
                    }

                    var tokenUrl = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/token";
                    var form = new Dictionary<string, string>
                    {
                        ["client_id"] = clientId,
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = settings.OAuthRefreshToken,
                        ["scope"] = "offline_access https://graph.microsoft.com/Mail.Send https://graph.microsoft.com/User.Read"
                    };

                    using var tokenResp = await SharedHttpClient.PostAsync(tokenUrl, new FormUrlEncodedContent(form));
                    string tokenJson = await tokenResp.Content.ReadAsStringAsync();
                    if (!tokenResp.IsSuccessStatusCode)
                    {
                        return (false, $"Sessão OAuth2 expirada ou inválida ({ExtractOAuthError(tokenJson)}). Clique em 'Iniciar Sessão Microsoft 365' novamente.");
                    }

                    using var doc = JsonDocument.Parse(tokenJson);
                    accessToken = doc.RootElement.GetProperty("access_token").GetString() ?? string.Empty;
                    if (doc.RootElement.TryGetProperty("refresh_token", out var newRt))
                    {
                        string refreshed = newRt.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(refreshed) && refreshed != settings.OAuthRefreshToken)
                        {
                            settings.OAuthRefreshToken = refreshed;
                            await SaveSettingsAsync(settings);
                        }
                    }

                    graphEndpoint = "https://graph.microsoft.com/v1.0/me/sendMail";
                }

                var recipients = ParseRecipients(settings.ToEmail)
                    .Select(r => new { emailAddress = new { address = r } })
                    .ToArray();

                var payload = new
                {
                    message = new
                    {
                        subject = subject,
                        body = new
                        {
                            contentType = "Text",
                            content = body
                        },
                        toRecipients = recipients
                    },
                    saveToSentItems = true
                };

                string jsonBody = JsonSerializer.Serialize(payload);
                using var request = new HttpRequestMessage(HttpMethod.Post, graphEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                using var sendResp = await SharedHttpClient.SendAsync(request);
                if (sendResp.IsSuccessStatusCode)
                {
                    return (true, $"E-mail enviado com sucesso via Microsoft 365 OAuth2 (Graph) para {settings.ToEmail.Trim()}.");
                }

                string errBody = await sendResp.Content.ReadAsStringAsync();
                return (false, $"Erro Microsoft Graph ({(int)sendResp.StatusCode}): {ExtractOAuthError(errBody)}");
            }
            catch (Exception ex)
            {
                return (false, $"Falha ao enviar via Microsoft 365 OAuth2: {ex.Message}");
            }
        }

        private static async Task<string> FetchGraphUserEmailAsync(string accessToken)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/me?$select=mail,userPrincipalName");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var resp = await SharedHttpClient.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return string.Empty;

                string json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("mail", out var mailProp) && !string.IsNullOrWhiteSpace(mailProp.GetString()))
                    return mailProp.GetString()!;
                if (doc.RootElement.TryGetProperty("userPrincipalName", out var upnProp) && !string.IsNullOrWhiteSpace(upnProp.GetString()))
                    return upnProp.GetString()!;
            }
            catch { }
            return string.Empty;
        }

        private static string ExtractOAuthError(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("error_description", out var desc))
                    return desc.GetString() ?? json;
                if (doc.RootElement.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                        return msg.GetString() ?? json;
                    if (err.ValueKind == JsonValueKind.String)
                        return err.GetString() ?? json;
                }
            }
            catch { }
            return json.Length > 300 ? json.Substring(0, 300) + "..." : json;
        }

        private static int GetFreeLoopbackPort()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private static string GeneratePkceVerifier()
        {
            byte[] bytes = RandomNumberGenerator.GetBytes(32);
            return Base64UrlEncode(bytes);
        }

        private static string ComputePkceChallenge(string verifier)
        {
            byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
            return Base64UrlEncode(hash);
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .Replace("+", "-")
                .Replace("/", "_")
                .TrimEnd('=');
        }

        /// <summary>
        /// Native Implicit SSL/TLS (port 465) SMTP sender for servers that do not use STARTTLS on 587.
        /// </summary>
        private static async Task SendImplicitSslAsync(SmtpSettings settings, bool useAuth, string subject, string body)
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

            if (useAuth)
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
                return "O servidor Microsoft 365 bloqueou o login SMTP básico (535 5.7.139: SMTP AUTH desativado no tenant). " +
                       "Selecione acima o modo 'Microsoft 365 (OAuth2 / Autenticação Moderna)' ou ative 'SMTP autenticado' em admin.microsoft.com → Utilizadores ativos → Correio → Gerir aplicações de e-mail.";
            }

            if (rawMessage.Contains("5.7.9", StringComparison.OrdinalIgnoreCase) ||
                rawMessage.Contains("Application-specific password", StringComparison.OrdinalIgnoreCase))
            {
                return "A conta exige uma Palavra-passe de Aplicação (2FA/MFA ativo). Crie uma App Password nas definições de segurança da sua conta de e-mail ou utilize o modo Microsoft 365 (OAuth2).";
            }

            if (rawMessage.Contains("535", StringComparison.OrdinalIgnoreCase) ||
                rawMessage.Contains("Authentication", StringComparison.OrdinalIgnoreCase))
            {
                return $"Autenticação SMTP recusada pelo servidor. Verifique o Utilizador e a Palavra-passe (ou use Microsoft 365 OAuth2). Detalhe: {rawMessage}";
            }

            return string.IsNullOrEmpty(statusCode)
                ? $"Falha ao enviar e-mail: {rawMessage}"
                : $"Erro SMTP ({statusCode}): {rawMessage}";
        }

        public static string ValidateSettings(SmtpSettings settings)
        {
            if (settings == null)
                return "Configuração de e-mail inválida.";

            if (settings.AuthMode == SmtpSettings.AuthModeOAuth2M365)
            {
                if (string.IsNullOrWhiteSpace(settings.OAuthClientId))
                    return "Indique o Client ID (ID da Aplicação) do Microsoft Entra ID (Azure).";
                if (!string.IsNullOrWhiteSpace(settings.OAuthClientSecret) &&
                    (string.IsNullOrWhiteSpace(settings.EffectiveFromEmail) || !settings.EffectiveFromEmail.Contains('@')))
                    return "No modo Client Secret, indique o E-mail de Remetente (ex.: pedro@calculorotina.com).";
                if (string.IsNullOrWhiteSpace(settings.ToEmail) || !settings.ToEmail.Contains('@'))
                    return "Indique um e-mail de destino válido.";
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(settings.Server))
                return "Indique o servidor SMTP (ex.: smtp.office365.com, smtp.gmail.com ou mail.seudominio.com).";
            if (settings.Port <= 0 || settings.Port > 65535)
                return "A porta SMTP deve estar entre 1 e 65535 (ex.: 587, 465 ou 25).";

            if (settings.AuthMode == SmtpSettings.AuthModeBasic && settings.RequiresAuth)
            {
                if (string.IsNullOrWhiteSpace(settings.Username))
                    return "Indique o utilizador SMTP para autenticação.";
                if (string.IsNullOrWhiteSpace(settings.Password))
                    return "Indique a palavra-passe SMTP.";
            }

            if (string.IsNullOrWhiteSpace(settings.EffectiveFromEmail) || !settings.EffectiveFromEmail.Contains('@'))
                return "Indique um e-mail de remetente válido.";
            if (string.IsNullOrWhiteSpace(settings.ToEmail) || !settings.ToEmail.Contains('@'))
                return "Indique um e-mail de destino válido.";

            return string.Empty;
        }

        public static string BuildDirectSendHostFromEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
                return string.Empty;
            string domain = email.Split('@').Last().Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(domain)) return string.Empty;
            return $"{domain.Replace('.', '-')}.mail.protection.outlook.com";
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
            catch { }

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
