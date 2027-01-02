using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Newtonsoft.Json.Linq;
using RoyalApps.Areas.API.Models;
using RoyalApps.Areas.api.Models.NotificationsModel;
using Newtonsoft.Json;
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
    public async Task MobilePromotionWebhook_RejectsUnsignedEvent()
    {
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["AppSettings:StripeMobileWebhookSecret"] = "whsec_local_test_only" })));
        using var client = factory.CreateClient();
        using var body = new StringContent("{\"type\":\"payment_intent.succeeded\"}", System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/Payment/webhook", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void PromotionLink_RoundTripsProviderServiceAndExpiry()
    {
        var provider = Guid.NewGuid();
        var service = Guid.NewGuid();
        var expiry = DateTimeOffset.FromUnixTimeSeconds(1900000000);
        var link = PromotionLink.Create(provider, service, expiry);
        Assert.True(PromotionLink.TryParse(link, out var actualProvider, out var actualService, out var actualExpiry));
        Assert.Equal(provider, actualProvider);
        Assert.Equal(service, actualService);
        Assert.Equal(expiry, actualExpiry);
        Assert.False(PromotionLink.TryParse(link + "?provider=other", out _, out _, out _));
        Assert.False(PromotionLink.TryParse("https://promotion/" + provider + "/" + service + "/1900000000", out _, out _, out _));
    }

    [Fact]
    public void LegacyOrderIdAliases_AreDeserialized()
    {
        var id = Guid.NewGuid();
        var body = "{\"id\":\"" + id + "\"}";
        Assert.Equal(id, JsonConvert.DeserializeObject<DeleteOrderRequest>(body)!.OrderId);
        Assert.Equal(id, JsonConvert.DeserializeObject<CloseOrderRequest>(body)!.OrderId);
        Assert.Equal(id, JsonConvert.DeserializeObject<OrderOpinionRequest>(body)!.OrderId);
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
    public async Task AccountTokenEndpoint_AcceptsAndroidJsonContract()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/Account/Token", new
        {
            userName = "borowik",
            password = "ValidPass123!"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(json["access_token"]?.ToString()));
        Assert.Equal("borowik", json["userName"]?.ToString());
    }

    [Fact]
    public async Task AccountTokenEndpoint_AcceptsLegacyFormContract()
    {
        var client = _factory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "borowik",
            ["password"] = "ValidPass123!"
        });

        var response = await client.PostAsync("/api/Account/Token", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(json["access_token"]?.ToString()));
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

    [Fact]
    public void ReRequest_AcceptsExistingIosContract()
    {
        var orderId = Guid.NewGuid();
        var payload = new JObject
        {
            ["id"] = orderId.ToString(),
            ["startDateTime"] = "2027-01-03 10:00",
            ["endDateTime"] = "2027-01-03 11:00",
            ["issueDescription"] = "Test request"
        };
        var request = payload.ToObject<OrderRealizationDateRequest>();
        Assert.NotNull(request);
        Assert.Equal(orderId, request.OrderId);
        Assert.Equal(new DateTime(2027, 1, 3, 10, 0, 0), request.RealizationDate);
        Assert.Equal(new DateTime(2027, 1, 3, 11, 0, 0), request.EndDateTime);
        Assert.Equal("Test request", request.Description);
    }

    [Fact]
    public void ReRequest_PreservesCurrentOrderIdAndRealizationDateContract()
    {
        var orderId = Guid.NewGuid();
        var payload = new JObject
        {
            ["orderId"] = orderId.ToString(),
            ["realizationDate"] = "2027-01-03T10:00:00",
            ["description"] = "Test request"
        };
        var request = payload.ToObject<OrderRealizationDateRequest>();
        Assert.NotNull(request);
        Assert.Equal(orderId, request.OrderId);
        Assert.Equal(new DateTime(2027, 1, 3, 10, 0, 0), request.RealizationDate);
        Assert.Equal("Test request", request.Description);
    }

    [Theory]
    [InlineData("imageString")]
    [InlineData("imageBase64")]
    public void ProfilePhoto_AcceptsBothMobileContracts(string propertyName)
    {
        var request = new JObject { [propertyName] = "dGVzdA==" }
            .ToObject<RoyalApps.Areas.api.Models.AccountModel.UploadUserPhoto>();
        Assert.NotNull(request);
        Assert.Equal("dGVzdA==", request.ImageBase64);
    }

    [Fact]
    public void ProviderProfile_AcceptsNumericAreaAndSelectedServiceIds()
    {
        var serviceId = Guid.NewGuid().ToString();
        var payload = new JObject
        {
            ["companyBusinessAreaId"] = 100000012,
            ["providedServices"] = new JArray(new JObject { ["serviceId"] = serviceId })
        };
        var profile = payload.ToObject<RoyalApps.Areas.api.Models.AccountModel.UserProfileExtend>();
        Assert.NotNull(profile);
        Assert.Equal("100000012", profile.CompanyBusinessAreaId);
        Assert.Equal(serviceId, Assert.Single(profile.ProvidedServices).serviceId);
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
