using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using RoyalApps.Infrastructure.Crm;

namespace ServiceApp.Mobile.Api.Tests;

/// <summary>
/// Opt-in, read-only integration probes. These tests never create, update, or delete
/// records. They remain inert in ordinary CI unless explicit isolated test settings exist.
/// </summary>
public sealed class SqlAndCrmIntegrationTests
{
    [Fact]
    public async Task Sql_IsolatedDatabase_AllowsReadOnlyConnectionAndSelectOne()
    {
        var connectionString = Environment.GetEnvironmentVariable("SERVICEAPP_TEST_SQL_CONNECTION_STRING");
        var expectedDatabase = Environment.GetEnvironmentVariable("SERVICEAPP_TEST_SQL_DATABASE");

        // No external SQL endpoint configured: leave the opt-in integration probe inactive.
        if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(expectedDatabase))
            return;

        var builder = new SqlConnectionStringBuilder(connectionString);
        Assert.False(builder.IntegratedSecurity && string.IsNullOrWhiteSpace(builder.DataSource));
        Assert.Equal(expectedDatabase, builder.InitialCatalog, ignoreCase: true);
        Assert.Contains("test", expectedDatabase, StringComparison.OrdinalIgnoreCase);
        Assert.True(builder.Encrypt, "The isolated SQL connection must require encryption.");
        Assert.True(builder.ConnectTimeout <= 15, "Use a bounded connection timeout.");
        Assert.False(builder.Pooling, "Disable pooling for isolated integration probes.");

        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        command.CommandTimeout = 10;
        var result = await command.ExecuteScalarAsync();
        Assert.Equal(1, Convert.ToInt32(result));
    }

    [Fact]
    public void Dataverse_Sandbox_CanAuthenticateAndResolveWhoAmI_ReadOnly()
    {
        var connectionString = Environment.GetEnvironmentVariable("SERVICEAPP_TEST_CRM_CONNECTION_STRING");
        var environment = Environment.GetEnvironmentVariable("SERVICEAPP_TEST_CRM_ENVIRONMENT");

        // Explicit sandbox marker is mandatory; no production CRM connection is accepted.
        if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(environment))
            return;

        Assert.Equal("sandbox", environment.Trim(), ignoreCase: true);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:CrmConnection"] = connectionString
            }).Build();

        var factory = new CrmClientFactory(configuration, NullLogger<CrmClientFactory>.Instance);
        Assert.True(factory.IsConfigured);

        var service = factory.CreateOrganizationService();
        var response = service.Execute(new WhoAmIRequest());
        Assert.IsType<WhoAmIResponse>(response);
        Assert.NotEqual(Guid.Empty, ((WhoAmIResponse)response).UserId);

        if (service is IDisposable disposable)
            disposable.Dispose();
    }
}
