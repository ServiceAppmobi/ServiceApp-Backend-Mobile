using System.Globalization;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;
using RoyalApps.Areas.api.Models.NotificationsModel;

namespace RoyalApps.Infrastructure.Notifications;

public interface IPushNotificationAdapter
{
    Task<string> SendPushAsync(IEnumerable<DeviceRegistration> devices, string message,
        PushActionType action = PushActionType.None, string identifier = null,
        CancellationToken cancellationToken = default);
}

public sealed class PushNotificationAdapter : IPushNotificationAdapter
{
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _environment;
    private static readonly SemaphoreSlim FirebaseInitializationLock = new(1, 1);

    public PushNotificationAdapter(IConfiguration configuration, IWebHostEnvironment environment)
    {
        _configuration = configuration;
        _environment = environment;
    }

    public async Task<string> SendPushAsync(IEnumerable<DeviceRegistration> devices, string message,
        PushActionType action = PushActionType.None, string identifier = null,
        CancellationToken cancellationToken = default)
    {
        var recipients = devices?.Where(d => d != null && !string.IsNullOrWhiteSpace(d.Handle)).ToList();
        if (recipients == null || string.IsNullOrWhiteSpace(message) ||
            (action != PushActionType.None && string.IsNullOrWhiteSpace(identifier)))
            return "Validation fault";
        if (recipients.Count == 0) return "No devices";

        try
        {
            var messaging = await GetMessagingAsync(cancellationToken);
            var data = new Dictionary<string, string> { ["alert"] = message };
            if (action != PushActionType.None)
            {
                data[action.ToString()] = identifier;
                if (Guid.TryParse(identifier, out _)) data["orderId"] = identifier;
                var clientType = action switch
                {
                    PushActionType.ProviderServicePending => "NewEnquiry",
                    PushActionType.ClientServiceAccepted => "OrderAccepted",
                    PushActionType.ProviderServiceClosed => "OrderCompleted",
                    PushActionType.ProviderServiceRating => "OrderRated",
                    PushActionType.ServicePromotion => "ServicePromotion",
                    _ => null
                };
                if (!string.IsNullOrWhiteSpace(clientType)) data["type"] = clientType;
            }

            var sent = 0;
            foreach (var device in recipients)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var notification = new Message
                {
                    Token = device.Handle,
                    Data = new Dictionary<string, string>(data),
                    Notification = new Notification { Title = "Service App", Body = message }
                };
                try
                {
                    await messaging.SendAsync(notification, cancellationToken);
                    sent++;
                }
                catch (FirebaseMessagingException)
                {
                    // Keep the legacy best-effort behavior: one invalid token must not block other recipients.
                }
            }
            return $"Sended {sent} of {recipients.Count}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "Critical error";
        }
    }

    private async Task<FirebaseMessaging> GetMessagingAsync(CancellationToken cancellationToken)
    {
        await FirebaseInitializationLock.WaitAsync(cancellationToken);
        try
        {
            FirebaseApp app;
            try
            {
                app = FirebaseApp.GetInstance("[DEFAULT]");
            }
            catch (InvalidOperationException)
            {
                var configuredPath = _configuration["AppSettings:FirebaseCredentialsPath"]
                    ?? _configuration["Firebase:CredentialsPath"]
                    ?? Environment.GetEnvironmentVariable("FIREBASE_CREDENTIALS_PATH");
                if (string.IsNullOrWhiteSpace(configuredPath) ||
                    configuredPath.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Firebase credentials path is not configured.");

                var path = Path.IsPathRooted(configuredPath)
                    ? configuredPath
                    : Path.Combine(_environment.ContentRootPath, configuredPath);
                if (!File.Exists(path))
                    throw new FileNotFoundException("Firebase credentials file was not found.", path);

                app = FirebaseApp.Create(new AppOptions
                {
                    Credential = GoogleCredential.FromFile(path)
                });
            }
            return FirebaseMessaging.GetMessaging(app);
        }
        finally
        {
            FirebaseInitializationLock.Release();
        }
    }
}
