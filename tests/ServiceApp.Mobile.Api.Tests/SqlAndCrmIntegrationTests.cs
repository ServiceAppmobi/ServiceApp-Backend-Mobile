using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Crm.Sdk.Messages;
using RoyalApps.Infrastructure.Crm;
using Xunit.Sdk;

namespace ServiceApp.Mobile.Api.Tests;

/// <summary>
/// Explicitly opt-in, read-only integration probes. Ordinary CI reports these as skipped,
/// not passed. When enabled, incomplete or unsafe configuration is a hard failure.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlAndCrmIntegrationTests
{
    [Fact]
    public async Task Sql_IsolatedDatabase_AllowsReadOnlyConnectionAndSelectOne()
    {
        RequireIntegrationOptIn();
        var connectionString = Required("SERVICEAPP_TEST_SQL_CONNECTION_STRING");
        var expectedDatabase = Required("SERVICEAPP_TEST_SQL_DATABASE");

        var builder = new SqlConnectionStringBuilder(connectionString);
        Assert.False(string.IsNullOrWhiteSpace(builder.DataSource), "An explicit isolated SQL server is required.");
        Assert.Equal(expectedDatabase, builder.InitialCatalog, ignoreCase: true);
        Assert.Contains("test", expectedDatabase, StringComparison.OrdinalIgnoreCase);
        Assert.True(builder.Encrypt, "The isolated SQL connection must require encryption.");
        Assert.True(builder.ConnectTimeout <= 15, "Use a bounded connection timeout.");
        builder.Pooling = false;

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
        RequireIntegrationOptIn();
        var connectionString = Required("SERVICEAPP_TEST_CRM_CONNECTION_STRING");
        var environment = Required("SERVICEAPP_TEST_CRM_ENVIRONMENT");
        Assert.Equal("sandbox", environment.Trim(), ignoreCase: true);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:CrmConnection"] = connectionString
            }).Build();

        var factory = new CrmClientFactory(configuration, NullLogger<CrmClientFactory>.Instance);
        Assert.True(factory.IsConfigured);

        var service = factory.CreateOrganizationService();
        try
        {
            var response = service.Execute(new WhoAmIRequest());
            Assert.IsType<WhoAmIResponse>(response);
            Assert.NotEqual(Guid.Empty, ((WhoAmIResponse)response).UserId);
        }
        finally
        {
            if (service is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private static void RequireIntegrationOptIn()
    {
        var enabled = Environment.GetEnvironmentVariable("SERVICEAPP_RUN_ISOLATED_INTEGRATION_TESTS");
        if (!string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase))
            throw SkipException.ForSkip(
                "Set SERVICEAPP_RUN_ISOLATED_INTEGRATION_TESTS=true in an isolated test job to run external integration probes.");
    }

    private static string Required(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.False(string.IsNullOrWhiteSpace(value), $"Required isolated integration setting {name} is missing.");
        return value!;
    }
}
