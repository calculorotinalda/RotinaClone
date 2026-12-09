using System.Threading;
using System.Threading.Tasks;
using RotinaClone.Domain.Models;

namespace RotinaClone.Domain.Interfaces
{
    public interface IEmailNotificationService
    {
        Task<SmtpSettings> LoadSettingsAsync();
        Task SaveSettingsAsync(SmtpSettings settings);
        Task<(bool Success, string Message)> SendEmailAsync(SmtpSettings settings, string subject, string body);
        Task<(bool Success, string Message)> SendNotificationIfEnabledAsync(string subject, string body);
        Task<(bool Success, string Message, string ConnectedAccount, string RefreshToken)> SignInMicrosoft365Async(
            SmtpSettings settings,
            CancellationToken cancellationToken = default);
    }
}
