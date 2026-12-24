using RoyalApps.Infrastructure.Notifications;

namespace RoyalApps.Infrastructure.Notifications;

/// <summary>
/// Retries idempotent Dataverse schema provisioning when the environment is
/// temporarily locked by a solution import/customisation operation.
/// </summary>
public sealed class DataverseNotificationSchemaHostedService : BackgroundService
{
    private readonly DataverseNotificationSchemaProvisioner _provisioner;
    private readonly ILogger<DataverseNotificationSchemaHostedService> _logger;

    public DataverseNotificationSchemaHostedService(
        DataverseNotificationSchemaProvisioner provisioner,
        ILogger<DataverseNotificationSchemaHostedService> logger)
    {
        _provisioner = provisioner;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the API bind its HTTP listener before making CRM metadata changes.
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        var retryDelay = TimeSpan.FromSeconds(30);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _provisioner.EnsureSchema();
                _logger.LogInformation("Dataverse notification schema provisioning completed successfully.");
                return;
            }
            catch (Exception ex) when (IsTransientCustomizationLock(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Dataverse is temporarily locked by a solution import/customisation. Retrying notification schema provisioning in {RetryDelaySeconds} seconds.",
                    retryDelay.TotalSeconds);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Dataverse notification schema provisioning stopped because the existing CRM identity returned a non-transient error.");
                return;
            }

            await Task.Delay(retryDelay, stoppingToken);
            retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 300));
        }
    }

    private static bool IsTransientCustomizationLock(Exception exception)
    {
        var detail = exception.ToString();
        return detail.Contains("0x80071151", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("CustomizationLockException", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("another [Import] running", StringComparison.OrdinalIgnoreCase);
    }
}
