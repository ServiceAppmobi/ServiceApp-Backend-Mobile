using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RoyalApps.Areas.api.Receptionist;

namespace RoyalApps.Infrastructure.Background;

public sealed class ReceptionistDeprovisioningWorker : BackgroundService
{
    private readonly ILogger<ReceptionistDeprovisioningWorker> _logger;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    public ReceptionistDeprovisioningWorker(ILogger<ReceptionistDeprovisioningWorker> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var dueTenants = ReceptionistStore.Instance.GetTenantsDueForDeprovisioning(now);
                foreach (var tenant in dueTenants)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    if (tenant == null || !tenant.IsDeprovisioningDue(now)) continue;

                    tenant.ApplyDeprovisioning();
                    ReceptionistStore.Instance.SaveTenant(tenant);
                    _logger.LogInformation(
                        "AI Receptionist deprovisioned for tenant {TenantId}; paid access ended at {PaidUntilUtc}.",
                        tenant.TenantId, tenant.PaidUntilUtc);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AI Receptionist deprovisioning sweep failed; due tenants will be retried.");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
