namespace RotinaClone.Domain.Models
{
    public class SmtpSettings
    {
        public const string AuthModeBasic = "Basic";
        public const string AuthModeOAuth2M365 = "OAuth2Microsoft365";
        public const string AuthModeNone = "None";

        public bool IsEnabled { get; set; } = false;
        public string AuthMode { get; set; } = AuthModeBasic;

        // Standard SMTP settings
        public string Server { get; set; } = string.Empty;
        public int Port { get; set; } = 587;
        public bool UseSsl { get; set; } = true;
        public bool RequiresAuth { get; set; } = true;
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string FromEmail { get; set; } = string.Empty;
        public string ToEmail { get; set; } = string.Empty;

        // Microsoft 365 Modern Authentication (OAuth2 / Microsoft Graph Mail.Send)
        public string OAuthTenantId { get; set; } = "organizations";
        public string OAuthClientId { get; set; } = string.Empty;
        public string OAuthClientSecret { get; set; } = string.Empty;
        public string OAuthRefreshToken { get; set; } = string.Empty;
        public string OAuthConnectedAccount { get; set; } = string.Empty;

        public string EffectiveFromEmail =>
            !string.IsNullOrWhiteSpace(FromEmail)
                ? FromEmail.Trim()
                : (!string.IsNullOrWhiteSpace(OAuthConnectedAccount) && AuthMode == AuthModeOAuth2M365
                    ? OAuthConnectedAccount.Trim()
                    : Username.Trim());
    }
}
