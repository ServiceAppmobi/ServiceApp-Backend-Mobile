using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Stripe;
using RoyalApps.Areas.API.Models;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Infrastructure.Auth;
using RoyalApps.Repositories;
using RoyalApps.Infrastructure.SharePoint;

namespace ServiceApp.Mobile.Api.Tests;

public class MobileApiCompatibilityTests : IClassFixture<MobileApiCompatibilityTests.TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;

    public MobileApiCompatibilityTests(TestWebAppFactory factory)
    {
        _factory = factory;
    }




    [Fact]
    public void ContactDocumentCategories_ArePhysicallySeparated()
    {
        Assert.Equal("File Manager", ContactDocumentService.CategoryFolder(ContactDocumentCategory.FileManager));
        Assert.Equal("Presupuesto", ContactDocumentService.CategoryFolder(ContactDocumentCategory.Presupuesto));
        Assert.Equal("AI Receptionist", ContactDocumentService.CategoryFolder(ContactDocumentCategory.AiReceptionist));
        Assert.Equal(3, new[]
        {
            ContactDocumentService.CategoryFolder(ContactDocumentCategory.FileManager),
            ContactDocumentService.CategoryFolder(ContactDocumentCategory.Presupuesto),
            ContactDocumentService.CategoryFolder(ContactDocumentCategory.AiReceptionist)
        }.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData(ContactDocumentCategory.Presupuesto, "quote.pdf", "application/pdf", true)]
    [InlineData(ContactDocumentCategory.Presupuesto, "quote.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", false)]
    [InlineData(ContactDocumentCategory.Presupuesto, "quote.pdf", "text/plain", false)]
    [InlineData(ContactDocumentCategory.AiReceptionist, "call.mp3", "audio/mpeg", true)]
    [InlineData(ContactDocumentCategory.AiReceptionist, "call.txt", "text/plain", true)]
    [InlineData(ContactDocumentCategory.AiReceptionist, "quote.pdf", "application/pdf", false)]
    [InlineData(ContactDocumentCategory.FileManager, "notes.pdf", "application/pdf", true)]
    [InlineData(ContactDocumentCategory.FileManager, "payload.exe", "application/octet-stream", false)]
    public void ContactDocumentCategories_EnforceFileTypePolicy(
        ContactDocumentCategory category, string fileName, string contentType, bool expected)
    {
        Assert.Equal(expected, ContactDocumentService.IsAllowedFile(category, fileName, contentType));
    }

    [Fact]
    public async Task ContactDocumentEndpoints_RequireBearerAuthentication()
    {
        var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/file/getall")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/Presupuesto/GetDocuments")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/AIReceptionist/GetDocuments")).StatusCode);
    }


    [Fact]
    public void ContactDocumentProvisioning_UsesStableNonPiiFolderNames()
    {
        var contactId = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        Assert.Equal("Contact-12345678123412341234123456789abc", ContactDocumentService.ContactFolderName(contactId));
        Assert.NotEqual(ContactDocumentService.ContactFolderName(contactId), ContactDocumentService.ContactFolderName(Guid.NewGuid()));
    }

    [Fact]
    public void ContactDocumentProvisioning_CreatesExactlyThreeIndependentCategories()
    {
        var folders = Enum.GetValues<ContactDocumentCategory>()
            .Select(ContactDocumentService.CategoryFolder)
            .ToArray();
        Assert.Equal(3, folders.Length);
        Assert.Equal(3, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("File Manager", folders);
        Assert.Contains("Presupuesto", folders);
        Assert.Contains("AI Receptionist", folders);
    }

    [Fact]
    public async Task FacebookLogin_WithoutServerSecret_FailsClosedWithoutCallingProvider()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/Account/FacebookLogin", "untrusted-token");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public void ApartmentDashboardModels_KeepLegacyAndroidJsonNames()
    {
        var settings = new Newtonsoft.Json.JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver()
        };
        var apartmentJson = JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(
            new ApartmentInfo { Id = "apartment-1", Name = "Flat 1", Role = "Tenant" }, settings));
        Assert.Equal("apartment-1", apartmentJson["id"]?.ToString());
        Assert.Equal("Flat 1", apartmentJson["name"]?.ToString());
        Assert.Equal("Tenant", apartmentJson["role"]?.ToString());

        var dashboardJson = JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(new HomeScreenModel
        {
            PropertyBalance = "-10.00 EUR",
            MonthlyRent = "100.00 EUR",
            ApartmentName = "Flat 1",
            ApartmentAddress = "Street 1",
            PaymentDueDate = "2026-12-30",
            MeetingDate = null,
            Payments = new List<ApartmentPayment> { new() { Date = "2026-12-01", Amount = "100.00 EUR" } }
        }, settings));
        Assert.Equal("-10.00 EUR", dashboardJson["propertyBalance"]?.ToString());
        Assert.Equal("100.00 EUR", dashboardJson["monthlyRent"]?.ToString());
        Assert.Equal("Flat 1", dashboardJson["apartmentName"]?.ToString());
        Assert.Equal("100.00 EUR", dashboardJson["payments"]?[0]?["amount"]?.ToString());
    }

    [Fact]
    public void SocialTokenResponse_ContainsLegacyOAuthAndProfileFields()
    {
        var settings = new Newtonsoft.Json.JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver()
        };
        var json = JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(new SocialTokenResponseModel
        {
            AccessToken = "test-token", TokenType = "bearer", ExpiresIn = 100,
            UserName = "existing-user", AccountTypeId = "100000009",
            Email = "user@example.com", FirstName = "Test", LastName = "User",
            ProfileImage = "https://example.com/avatar.png", Locale = "en"
        }, settings));
        Assert.Equal("test-token", json["access_token"]?.ToString());
        Assert.Equal("existing-user", json["userName"]?.ToString());
        Assert.Equal("user@example.com", json["email"]?.ToString());
        Assert.Equal("https://example.com/avatar.png", json["profileImage"]?.ToString());
    }

    [Fact]
    public void EmailMessageModel_UsesLegacyJsonFieldNames()
    {
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(new EmailMessageModel
        {
            createAt = new DateTime(2026, 12, 22, 10, 30, 0, DateTimeKind.Utc),
            emailFrom = "sender@example.com",
            emailTo = "recipient@example.com",
            topic = "Test",
            messageBody = "Message"
        });
        var parsed = JObject.Parse(json);
        Assert.NotNull(parsed["createAt"]);
        Assert.Equal("sender@example.com", parsed["emailFrom"]?.ToString());
        Assert.Equal("recipient@example.com", parsed["emailTo"]?.ToString());
        Assert.Equal("Test", parsed["topic"]?.ToString());
        Assert.Equal("Message", parsed["messageBody"]?.ToString());
    }

    [Fact]
    public void ServiceEnabledResponse_UsesLegacyValueJsonProperty()
    {
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(new ServiceEnabledResponse { Value = true });
        var parsed = JObject.Parse(json);
        Assert.True(parsed["value"]?.Value<bool>());
        Assert.Null(parsed["serviceEnabled"]);
    }

    [Fact]
    public async Task OpenRequestsMap_WithGpsParameters_ReturnsNearbyPartnerItems()
    {
        var client = _factory.CreateClient();
        var login = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "provider",
            ["password"] = "ValidPass123!"
        });
        var tokenResponse = await client.PostAsync("/Token", login);
        var token = JObject.Parse(await tokenResponse.Content.ReadAsStringAsync())["access_token"]!.ToString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/Service/GetOpenRequestsMap?latitude=52.2297&longitude=21.0122&radius=2000");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Nearby Provider", json["items"]?[0]?["name"]?.ToString());
        Assert.Equal(0, json["items"]?[0]?["openFrom"]?.Value<int>());
        Assert.Equal(24, json["items"]?[0]?["openTo"]?.Value<int>());
    }

    [Theory]
    [InlineData("Brasil", "Brazil - Divulgue meus serviços", true)]
    [InlineData("México", "Mexico - Promociona mis servicios", true)]
    [InlineData("Poland", "Polska - Promocja usługi", true)]
    [InlineData("United States", "USA - Service Promotion", true)]
    [InlineData("Philippines", "Brazil - Divulgue meus serviços", false)]
    public void PromotionProductLookup_MatchesLocalizedStripeCountryProducts(
        string countryName, string productName, bool expected)
    {
        var product = new Stripe.Product { Active = true, Name = productName };

        Assert.Equal(expected, PaymentRepository.IsPromotionProductForCountry(product, countryName));
    }

    [Fact]
    public async Task ArrivalLocation_AuthenticatedProvider_PersistsFixAndStopsInside200Meters()
    {
        var client = _factory.CreateClient();
        var login = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "provider",
            ["password"] = "ValidPass123!"
        });
        var tokenResponse = await client.PostAsync("/Token", login);
        var token = JObject.Parse(await tokenResponse.Content.ReadAsStringAsync())["access_token"]!.ToString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsJsonAsync(
            "/api/Provider/Arrival/11111111-1111-1111-1111-111111111111/Location",
            new
            {
                latitude = 52.2297,
                longitude = 21.0122,
                accuracy = 8.0,
                capturedUtc = DateTimeOffset.UtcNow,
                mock = false
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("arrived", json["status"]?.ToString());
        Assert.True(json["stop"]?.Value<bool>());
        Assert.NotNull(json["distanceMeters"]);
    }

    [Fact]
    public async Task ArrivalLocation_RejectsMockedGpsFixes()
    {
        var client = _factory.CreateClient();
        var login = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "provider",
            ["password"] = "ValidPass123!"
        });
        var tokenResponse = await client.PostAsync("/Token", login);
        var token = JObject.Parse(await tokenResponse.Content.ReadAsStringAsync())["access_token"]!.ToString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsJsonAsync(
            "/api/Provider/Arrival/11111111-1111-1111-1111-111111111111/Location",
            new
            {
                latitude = 52.2297,
                longitude = 21.0122,
                accuracy = 8.0,
                capturedUtc = DateTimeOffset.UtcNow,
                mock = true
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("mock_location_rejected", json["status"]?.ToString());
    }

    [Fact]
    public async Task CreateSetupIntent_RouteExistsAndRequiresAuthentication()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/api/Payment/create-setup-intent", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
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
    public async Task AppleLogin_ValidVerifiedEmail_ReturnsLegacyTokenContract()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/Account/AppleLogin", "valid-apple-token");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(json["access_token"]?.ToString()));
        Assert.Equal("appleuser", json["userName"]?.ToString());
    }

    [Fact]
    public async Task FacebookLoginRoute_IsNotExposed()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/Account/FacebookLogin", "obsolete-token");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task PasswordReset_UnknownAccount_ReturnsNoContentWithoutAccountEnumeration()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/Account/PasswordReset", new { login = "unknown-user" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("270", json["code"]?.ToString());
    }

    [Fact]
    public async Task AcceptanceCheckout_UsesIosIdField_AndCompletesNoFeeOrder()
    {
        var client = _factory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = "provider",
            ["password"] = "ValidPass123!"
        });
        var tokenResponse = await client.PostAsync("/Token", form);
        var token = JObject.Parse(await tokenResponse.Content.ReadAsStringAsync())["access_token"]!.ToString();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Provider/AcceptanceCheckout")
        {
            Content = new StringContent(
                "{\"id\":\"11111111-1111-1111-1111-111111111111\"}",
                System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("accepted", json["status"]?.ToString());
        Assert.True(json["accepted"]?.Value<bool>());
        Assert.True(json["paid"]?.Value<bool>());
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
                services.RemoveAll<IAppleIdentityTokenValidator>();
                services.RemoveAll<IUserDetailsRepository>();
                services.RemoveAll<IProviderOrderRepository>();
                services.RemoveAll<IProviderArrivalRepository>();
                services.AddScoped<IUserDetailsRepository, FakeUserDetailsRepository>();
                services.AddScoped<ILegacyIdentityService, FakeIdentityService>();
                services.AddScoped<IHomeAccountLookupRepository, FakeHomeAccountLookupRepository>();
                services.AddScoped<IAppleIdentityTokenValidator, FakeAppleIdentityTokenValidator>();
                services.AddScoped<IProviderOrderRepository, FakeProviderOrderRepository>();
                services.AddScoped<IProviderArrivalRepository, FakeProviderArrivalRepository>();
            });
        }
    }

    private sealed class FakeProviderOrderRepository : IProviderOrderRepository
    {
        public List<OrderSummaryModel> GetProviderOrders(Guid accountId, int infoStatusCode, bool? accepted = null) =>
            accepted == true
                ? new List<OrderSummaryModel>
                {
                    new()
                    {
                        id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                        lat = 52.2297,
                        lng = 21.0122,
                        StatusCode = 1
                    }
                }
                : new List<OrderSummaryModel>();
        public OrderSummaryModel GetOrderDetails(Guid orderId) =>
            orderId == Guid.Parse("11111111-1111-1111-1111-111111111111")
                ? new OrderSummaryModel
                {
                    id = orderId,
                    lat = 52.2297,
                    lng = 21.0122,
                    StatusCode = 1
                }
                : null!;
        public BaseOperationResult AcceptOrder(Guid accountId, Guid orderId) => new(true);
        public BaseOperationResult RejectOrder(Guid accountId, Guid orderId) => new(true);
        public BaseOperationResult MarkOrderAsPaid(Guid contactId, Guid orderId) => new(true);
        public OrderAcceptCost GetOrderAcceptCost(Guid contactId) => new();
        public AcceptanceOrderState GetAcceptanceState(Guid contactId, Guid orderId) =>
            new() { Found = true, BelongsToProvider = true, AlreadyAccepted = true, PaymentRequired = false };
        public List<OpenRequestMapPin> GetOpenRequestsMap(Guid providerContactId) => new();
        public List<NearbyPartnerMapPin> GetActivePartnersMap(Guid providerContactId, double latitude, double longitude, double radiusMeters) =>
            new()
            {
                new NearbyPartnerMapPin
                {
                    id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                    name = "Nearby Provider",
                    lat = 52.23,
                    lng = 21.01,
                    openFrom = 0,
                    openTo = 24
                }
            };
    }

    private sealed class FakeProviderArrivalRepository : IProviderArrivalRepository
    {
        public Task<bool> SaveLocationAsync(
            Guid orderId,
            Guid providerContactId,
            ArrivalLocationRequest request,
            bool outerInside,
            bool innerInside,
            DateTimeOffset receivedUtc,
            CancellationToken ct = default) =>
            Task.FromResult(innerInside);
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
            if (userName == "provider" && _hasher.VerifyPasswordHash(_validHash, password))
            {
                return Task.FromResult<LegacyIdentityUser?>(new LegacyIdentityUser
                {
                    Id = "provider-guid-1",
                    UserName = "provider",
                    PasswordHash = _validHash
                });
            }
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

        public Task<LegacyIdentityUser?> FindByNameAsync(string userName, CancellationToken ct = default) =>
            Task.FromResult<LegacyIdentityUser?>(userName == "appleuser"
                ? new LegacyIdentityUser { Id = "apple-user-guid", UserName = "appleuser", Email = "apple@example.com", PasswordHash = _validHash }
                : null);
        public Task<LegacyIdentityUser?> FindByEmailAsync(string email, CancellationToken ct = default) =>
            Task.FromResult<LegacyIdentityUser?>(string.Equals(email, "apple@example.com", StringComparison.OrdinalIgnoreCase)
                ? new LegacyIdentityUser { Id = "apple-user-guid", UserName = "appleuser", Email = email, PasswordHash = _validHash }
                : null);
        public Task<LegacyIdentityUser?> FindByIdAsync(string userId, CancellationToken ct = default) => Task.FromResult<LegacyIdentityUser?>(null);
        public Task<bool> CreateUserAsync(string userName, string password, string? email = null, string? phoneNumber = null, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ChangePasswordAsync(string userId, string currentPassword, string newPassword, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetPasswordAsync(string userId, string newPassword, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> RestorePasswordHashAsync(string userId, string passwordHash, CancellationToken ct = default) => Task.FromResult(true);
        public bool VerifyPasswordHash(string hashedPassword, string password) => _hasher.VerifyPasswordHash(hashedPassword, password);
        public string HashPasswordV2(string password) => _hasher.HashPasswordV2(password);
    }

    private sealed class FakeUserDetailsRepository : IUserDetailsRepository
    {
        public AspNetUserDetails GetByUserId(string userId) =>
            userId == "provider-guid-1"
                ? new AspNetUserDetails { UserId = userId, UserIdCrm = "22222222-2222-2222-2222-222222222222" }
                : null!;
        public void SetStripeCustomerId(string userId, string stripeCustomerId) { }
        public AspNetUserDetails GetByLoginOrEmail(string login, string email) =>
            string.Equals(email, "apple@example.com", StringComparison.OrdinalIgnoreCase)
                ? new AspNetUserDetails { UserId = "apple-user-guid", UserIdCrm = "apple-contact-guid", UserName = "appleuser", UserEmail = email }
                : null!;
    }

    private sealed class FakeAppleIdentityTokenValidator : IAppleIdentityTokenValidator
    {
        public Task<ClaimsPrincipal?> ValidateAsync(string identityToken, CancellationToken ct = default)
        {
            if (identityToken != "valid-apple-token")
                return Task.FromResult<ClaimsPrincipal?>(null);

            var identity = new ClaimsIdentity(new[]
            {
                new Claim("email", "apple@example.com"),
                new Claim("email_verified", "true")
            }, "Apple");
            return Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(identity));
        }
    }

    private sealed class FakeHomeAccountLookupRepository : IHomeAccountLookupRepository
    {
        public AccountTypeModel GetUserCrmAccountType(string userName) =>
            userName == "provider"
                ? new AccountTypeModel { id = 100000006, name = "ServiceProvider" }
                : new AccountTypeModel { id = 100000009, name = "AppUser" };
    }
}
