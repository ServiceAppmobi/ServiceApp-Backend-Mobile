using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Newtonsoft.Json.Linq;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Repositories;

namespace ServiceApp.Mobile.Api.Tests;

public class MobileApiCompatibilityTests : IClassFixture<MobileApiCompatibilityTests.TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;

    public MobileApiCompatibilityTests(TestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void PresupuestoPdf_ContainsQuoteWarrantyAndUsageSections()
    {
        var request = new PresupuestoArchiveRequest(
            "Q-2026-001", "Mariana Lopez", "client@example.com",
            "Electricista", "Calle Sol 12", "ServiceApp Demo",
            "Instalacion de tablero", 2400m, "EUR", null,
            DateText: "21/12/2026", Country: "España", CountryCode: "ES",
            CountryLaw: "Normativa local de consumo", CountryDescription: "Informacion al consumidor",
            TaxId: "B12345678", ProviderPhone: "+34123456789",
            ProviderEmail: "provider@example.com", InstallationDate: "22/12/2026",
            PaymentMethod: "Transferencia", PackageName: "completo",
            Labor: 700m, Materials: 500m, Discount: 50m,
            Services: new[] { new PresupuestoArchiveLineItem("Instalacion de tablero", 1250m) });

        var pdfType = typeof(Program).Assembly.GetType("RoyalApps.Repositories.QuotePdf", throwOnError: true)!;
        var create = pdfType.GetMethod("Create", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var bytes = (byte[])create.Invoke(null, new object[] { request })!;
        var content = System.Text.Encoding.Latin1.GetString(bytes);

        Assert.StartsWith("%PDF-1.4", content);
        Assert.Contains("/Count 3", content);
        Assert.Contains("PRESUPUESTO", content);
        Assert.Contains("GARANTÍA DEL SERVICIO", content);
        Assert.Contains("MANUAL DE USO Y CUIDADO", content);
        Assert.Contains("Mariana Lopez", content);
        Assert.Contains("Instalacion de tablero", content);
        Assert.Contains("provider@example.com", content);
        Assert.Contains("Firma del cliente", content);
    }

    [Fact]
    public void PresupuestoPdf_PaginatesLongQuotesWithoutDroppingFinalItems()
    {
        var services = Enumerable.Range(1, 120)
            .Select(i => new PresupuestoArchiveLineItem($"Line item {i:000}", 10m))
            .ToArray();
        var request = new PresupuestoArchiveRequest(
            "Q-LONG", "Test Customer", "customer@example.com", "Electricista",
            "Calle Sol 12", "ServiceApp Demo", "Long quote", 1200m, "EUR", null,
            Services: services);

        var pdfType = typeof(Program).Assembly.GetType("RoyalApps.Repositories.QuotePdf", throwOnError: true)!;
        var create = pdfType.GetMethod("Create", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var content = System.Text.Encoding.Latin1.GetString((byte[])create.Invoke(null, new object[] { request })!);
        var pageCount = System.Text.RegularExpressions.Regex.Match(content, @"/Count (\\d+)");

        Assert.True(pageCount.Success);
        Assert.True(int.Parse(pageCount.Groups[1].Value) > 3);
        Assert.Contains("Line item 120", content);
    }

    [Fact]
    public async Task HealthEndpoint_ReturnsHealthyOnDotNet10Linux()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("healthy", json["status"]?.ToString());
        Assert.Contains(".NET 10", json["runtime"]?.ToString() ?? string.Empty);
    }

    [Fact]
    public async Task LegacyPasswordHasher_VerifiesAspNetIdentityV2Hash()
    {
        var config = new ConfigurationBuilder().Build();
        var service = new LegacyIdentityService(config);

        var hash = service.HashPasswordV2("TestPassword123!");
        Assert.True(service.VerifyPasswordHash(hash, "TestPassword123!"));
        Assert.False(service.VerifyPasswordHash(hash, "WrongPassword"));
    }

    [Fact]
    public async Task TokenEndpoint_ValidCredentials_ReturnsLegacyOAuthContract()
    {
        var client = _factory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "borowik",
            ["password"] = "ValidPass123!"
        });

        var response = await client.PostAsync("/Token", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(json["access_token"]?.ToString()));
        Assert.Equal("bearer", json["token_type"]?.ToString());
        Assert.Equal("borowik", json["userName"]?.ToString());
        Assert.Equal("100000009", json["accountTypeId"]?.ToString());
        Assert.NotNull(json[".issued"]);
        Assert.NotNull(json[".expires"]);
    }

    [Fact]
    public async Task TokenEndpoint_InvalidCredentials_ReturnsE107()
    {
        var client = _factory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "borowik",
            ["password"] = "wrong"
        });

        var response = await client.PostAsync("/Token", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("107", json["error"]?.ToString());
    }

    [Fact]
    public async Task Authentication_IsTokenValid_Returns204WithValidBearerToken_And400E280Without()
    {
        var client = _factory.CreateClient();

        // Without token -> 400 E280
        var unauthResponse = await client.GetAsync("/api/Authentication/IsTokenValid");
        Assert.Equal(HttpStatusCode.BadRequest, unauthResponse.StatusCode);
        var errJson = JObject.Parse(await unauthResponse.Content.ReadAsStringAsync());
        Assert.Equal("280", errJson["code"]?.ToString());

        // Obtain token via /Token
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "borowik",
            ["password"] = "ValidPass123!"
        });
        var tokenResp = await client.PostAsync("/Token", form);
        var token = JObject.Parse(await tokenResp.Content.ReadAsStringAsync())["access_token"]!.ToString();

        // With valid Bearer token -> 204 NoContent
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/Authentication/IsTokenValid");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var authResponse = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.NoContent, authResponse.StatusCode);
    }

    public class TestWebAppFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AppSettings:ValidateApiKey"] = "false",
                    ["Jwt:SigningKey"] = "Test-Signing-Key-For-ServiceApp-Mobile-Api-32-Chars!"
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILegacyIdentityService>();
                services.RemoveAll<IHomeAccountLookupRepository>();
                services.AddScoped<ILegacyIdentityService, FakeIdentityService>();
                services.AddScoped<IHomeAccountLookupRepository, FakeHomeAccountLookupRepository>();
            });
        }
    }

    private sealed class FakeIdentityService : ILegacyIdentityService
    {
        private readonly LegacyIdentityService _hasher = new(new ConfigurationBuilder().Build());
        private readonly string _validHash;

        public FakeIdentityService()
        {
            _validHash = _hasher.HashPasswordV2("ValidPass123!");
        }

        public Task<LegacyIdentityUser?> FindAsync(string userName, string password, CancellationToken ct = default)
        {
            if (userName == "borowik" && _hasher.VerifyPasswordHash(_validHash, password))
            {
                return Task.FromResult<LegacyIdentityUser?>(new LegacyIdentityUser
                {
                    Id = "user-guid-1",
                    UserName = "borowik",
                    PasswordHash = _validHash
                });
            }
            return Task.FromResult<LegacyIdentityUser?>(null);
        }

        public Task<LegacyIdentityUser?> FindByNameAsync(string userName, CancellationToken ct = default) => Task.FromResult<LegacyIdentityUser?>(null);
        public Task<LegacyIdentityUser?> FindByIdAsync(string userId, CancellationToken ct = default) => Task.FromResult<LegacyIdentityUser?>(null);
        public Task<bool> CreateUserAsync(string userName, string password, string? email = null, string? phoneNumber = null, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ChangePasswordAsync(string userId, string currentPassword, string newPassword, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetPasswordAsync(string userId, string newPassword, CancellationToken ct = default) => Task.FromResult(true);
        public bool VerifyPasswordHash(string hashedPassword, string password) => _hasher.VerifyPasswordHash(hashedPassword, password);
        public string HashPasswordV2(string password) => _hasher.HashPasswordV2(password);
    }

    private sealed class FakeHomeAccountLookupRepository : IHomeAccountLookupRepository
    {
        public AccountTypeModel GetUserCrmAccountType(string userName) => new() { id = 100000009, name = "AppUser" };
    }
}
