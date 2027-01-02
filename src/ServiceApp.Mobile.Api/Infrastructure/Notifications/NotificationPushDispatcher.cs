using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Microsoft.IdentityModel.Tokens;
using RoyalApps.Areas.api.Models.NotificationsModel;

namespace RoyalApps.Infrastructure.Notifications;

public interface INotificationPushDispatcher
{
    Task<bool> SendAsync(DeviceRegistration device, string title, string body, string deepLink, Guid notificationId, Guid campaignId, CancellationToken cancellationToken = default);
}

public sealed class NotificationPushDispatcher : INotificationPushDispatcher
{
    private static readonly object FirebaseLock = new();
    private static FirebaseApp? _firebaseApp;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<NotificationPushDispatcher> _logger;

    public NotificationPushDispatcher(IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<NotificationPushDispatcher> logger)
    {
        _configuration = configuration;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<bool> SendAsync(DeviceRegistration device, string title, string body, string deepLink, Guid notificationId, Guid campaignId, CancellationToken cancellationToken = default)
    {
        if (device == null || string.IsNullOrWhiteSpace(device.Handle)) return false;
        try
        {
            if (device.Platform == DevicePlatform.Android)
                return await SendFcmAsync(device.Handle, title, body, deepLink, notificationId, campaignId, cancellationToken);
            if (device.Platform == DevicePlatform.IoS)
                return await SendApnsAsync(device.Handle, title, body, deepLink, notificationId, campaignId, cancellationToken);
            _logger.LogWarning("Push platform {Platform} is not supported", device.Platform);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Push dispatch failed for device {DeviceId} ({Platform})", device.DeviceId, device.Platform);
            return false;
        }
    }

    private async Task<bool> SendFcmAsync(string token, string title, string body, string deepLink, Guid notificationId, Guid campaignId, CancellationToken cancellationToken)
    {
        var json = _configuration["Push:FirebaseServiceAccountJson"];
        if (string.IsNullOrWhiteSpace(json))
        {
            _logger.LogWarning("FCM is not configured: Push:FirebaseServiceAccountJson is missing");
            return false;
        }

        FirebaseApp app;
        lock (FirebaseLock)
        {
            _firebaseApp ??= FirebaseApp.Create(
                new AppOptions { Credential = GoogleCredential.FromJson(json) },
                "ServiceAppPush");
            app = _firebaseApp;
        }

        var message = new Message
        {
            Token = token,
            // Data-only high-priority FCM lets the existing MyFirebaseMessagingService
            // build the tray notification and preserve routing extras on the tap intent.
            Data = new Dictionary<string, string>
            {
                ["title"] = title,
                ["body"] = body,
                ["deepLink"] = deepLink ?? string.Empty,
                ["type"] = PromotionLink.TryParse(deepLink ?? string.Empty, out _, out _, out _) ? "service_promotion" : "crm_campaign",
                ["notificationId"] = notificationId.ToString("D"),
                ["campaignId"] = campaignId.ToString("D")
            },
            Android = new AndroidConfig { Priority = Priority.High }
        };
        var result = await FirebaseMessaging.GetMessaging(app).SendAsync(message, false, cancellationToken);
        return !string.IsNullOrWhiteSpace(result);
    }

    private async Task<bool> SendApnsAsync(string deviceToken, string title, string body, string deepLink, Guid notificationId, Guid campaignId, CancellationToken cancellationToken)
    {
        var teamId = _configuration["Push:ApnsTeamId"];
        var keyId = _configuration["Push:ApnsKeyId"];
        var bundleId = _configuration["Push:ApnsBundleId"];
        var privateKey = _configuration["Push:ApnsPrivateKeyPem"];
        if (string.IsNullOrWhiteSpace(teamId) || string.IsNullOrWhiteSpace(keyId)
            || string.IsNullOrWhiteSpace(bundleId) || string.IsNullOrWhiteSpace(privateKey))
        {
            _logger.LogWarning("APNs is not configured; required Push:ApnsTeamId, ApnsKeyId, ApnsBundleId and ApnsPrivateKeyPem");
            return false;
        }

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(privateKey);
        var signingKey = new ECDsaSecurityKey(ecdsa) { KeyId = keyId };
        var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.EcdsaSha256);
        var now = DateTime.UtcNow;
        var claims = new[] { new System.Security.Claims.Claim("iat", new DateTimeOffset(now).ToUnixTimeSeconds().ToString(), System.Security.Claims.ClaimValueTypes.Integer64) };
        var jwt = new JwtSecurityToken(teamId, null, claims, now.AddMinutes(-1), now.AddMinutes(55), credentials);
        var bearer = new JwtSecurityTokenHandler().WriteToken(jwt);

        var useSandbox = bool.TryParse(_configuration["Push:ApnsUseSandbox"], out var sandbox) && sandbox;
        var host = useSandbox ? "https://api.sandbox.push.apple.com" : "https://api.push.apple.com";
        var url = $"{host}/3/device/{Uri.EscapeDataString(deviceToken)}";
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            aps = new { alert = new { title, body }, sound = "default" },
            deepLink = deepLink ?? string.Empty,
            type = PromotionLink.TryParse(deepLink ?? string.Empty, out _, out _, out _) ? "service_promotion" : "crm_campaign",
            notificationId = notificationId.ToString("D"),
            campaignId = campaignId.ToString("D")
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("bearer", bearer);
        request.Headers.TryAddWithoutValidation("apns-topic", bundleId);
        request.Headers.TryAddWithoutValidation("apns-push-type", "alert");
        request.Headers.TryAddWithoutValidation("apns-priority", "10");

        using var response = await _httpClientFactory.CreateClient("apns").SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning("APNs returned {StatusCode}: {Response}", (int)response.StatusCode, responseBody);
            return false;
        }
        return true;
    }
}
