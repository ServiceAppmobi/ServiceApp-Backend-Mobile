using System.Security.Cryptography;
using System.Text.Json;

namespace RoyalApps.Infrastructure.Notifications;

/// <summary>
/// Validates the existing FCM service-account JSON and APNs signing key at
/// runtime without logging or exposing credential material.
/// </summary>
public sealed class NotificationProviderConfigurationHostedService : BackgroundService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<NotificationProviderConfigurationHostedService> _logger;

    public NotificationProviderConfigurationHostedService(
        IConfiguration configuration,
        ILogger<NotificationProviderConfigurationHostedService> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        ValidateFirebase();
        ValidateApns();
    }

    private void ValidateFirebase()
    {
        try
        {
            var json = _configuration["Push:FirebaseServiceAccountJson"];
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidOperationException("FCM service-account JSON is not configured.");

            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() != "service_account"
                || string.IsNullOrWhiteSpace(root.GetProperty("project_id").GetString())
                || string.IsNullOrWhiteSpace(root.GetProperty("client_email").GetString())
                || string.IsNullOrWhiteSpace(root.GetProperty("private_key").GetString()))
                throw new InvalidOperationException("FCM service-account JSON is missing required service-account fields.");

            using var rsa = RSA.Create();
            rsa.ImportFromPem(root.GetProperty("private_key").GetString());

            _logger.LogInformation("FCM service-account JSON and RSA private key validation passed.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FCM service-account configuration validation failed. Credential values were not logged.");
        }
    }

    private void ValidateApns()
    {
        try
        {
            var teamId = _configuration["Push:ApnsTeamId"];
            var keyId = _configuration["Push:ApnsKeyId"];
            var bundleId = _configuration["Push:ApnsBundleId"];
            var privateKey = _configuration["Push:ApnsPrivateKeyPem"];
            var sandboxText = _configuration["Push:ApnsUseSandbox"];

            if (string.IsNullOrWhiteSpace(teamId)
                || string.IsNullOrWhiteSpace(keyId)
                || string.IsNullOrWhiteSpace(bundleId)
                || string.IsNullOrWhiteSpace(privateKey)
                || !bool.TryParse(sandboxText, out var sandbox))
                throw new InvalidOperationException("APNs team, key, bundle, private-key or sandbox configuration is missing/invalid.");

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(privateKey);

            _logger.LogInformation(
                "APNs signing key validation passed for bundle {BundleId}; sandbox mode is {SandboxMode}.",
                bundleId, sandbox);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "APNs signing-key configuration validation failed. Credential values were not logged.");
        }
    }
}
