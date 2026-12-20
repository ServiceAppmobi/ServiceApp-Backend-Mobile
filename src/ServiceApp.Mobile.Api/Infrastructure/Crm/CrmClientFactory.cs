using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;

namespace RoyalApps.Infrastructure.Crm;

public interface ICrmClientFactory
{
    IOrganizationService CreateOrganizationService();
    bool IsConfigured { get; }
}

/// <summary>
/// Cross-platform .NET 10 Linux replacement for legacy Microsoft.Xrm.Tooling.Connector.CrmServiceClient.
/// Uses Microsoft.PowerPlatform.Dataverse.Client.ServiceClient.
/// </summary>
public class CrmClientFactory : ICrmClientFactory
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<CrmClientFactory> _logger;

    public CrmClientFactory(IConfiguration configuration, ILogger<CrmClientFactory> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    private string? GetConnectionString()
    {
        return _configuration.GetConnectionString("CrmConnection")
            ?? _configuration["AppSettings:CrmConnectionString"]
            ?? _configuration["CrmConnection"];
    }

    public bool IsConfigured
    {
        get
        {
            var cs = GetConnectionString();
            return !string.IsNullOrWhiteSpace(cs)
                && !cs.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase);
        }
    }

    public IOrganizationService CreateOrganizationService()
    {
        var cs = GetConnectionString();
        if (string.IsNullOrWhiteSpace(cs) || cs.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("CRM connection string (ConnectionStrings:CrmConnection) is not configured.");
        }

        var client = new ServiceClient(cs, _logger);
        if (!client.IsReady)
        {
            _logger.LogError("Failed to connect to Dynamics CRM/Dataverse: {Error}", client.LastError);
            throw new InvalidOperationException($"Unable to connect to Dynamics CRM/Dataverse: {client.LastError}", client.LastException);
        }

        return client;
    }
}
