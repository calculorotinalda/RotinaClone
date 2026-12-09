namespace RotinaClone.Domain.Models
{
    public class SmtpSettings
    {
        public bool IsEnabled { get; set; } = false;
        public string Server { get; set; } = string.Empty;
        public int Port { get; set; } = 587;
        public bool UseSsl { get; set; } = true;
        public bool RequiresAuth { get; set; } = true;
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string FromEmail { get; set; } = string.Empty;
        public string ToEmail { get; set; } = string.Empty;

        public string EffectiveFromEmail =>
            !string.IsNullOrWhiteSpace(FromEmail) ? FromEmail.Trim() : Username.Trim();
    }
}
