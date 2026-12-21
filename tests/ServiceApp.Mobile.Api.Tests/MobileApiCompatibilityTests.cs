using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Newtonsoft.Json.Linq;
using RoyalApps.Areas.API.Models;
using RoyalApps.Areas.api.Receptionist;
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
    public async Task PaymentStripeWebhook_DoesNotAcknowledgeWhenWebhookSecretIsMissing()
    {
        var client = _factory.CreateClient();
        using var content = new StringContent("""{"type":"payment_intent.succeeded","data":{"object":{"metadata":{}}}}""");

        var response = await client.PostAsync("/api/Payment/webhook", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("stripe_webhook_secret_not_configured", json["error"]?.ToString());
    }

    [Fact]
    public async Task PaymentStripeWebhook_AcceptsValidSignedLegacyApiVersionEvent()
    {
        const string secret = "whsec_serviceapp_test_secret";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = """{"id":"evt_payment_valid","object":"event","api_version":"2018-09-24","created":1538742675,"data":{"object":{"object":"foo","integer":42,"string":"Hello"}},"livemode":false,"pending_webhooks":0,"request":{"id":"req_test","idempotency_key":"key-test"},"type":"foo.created"}""";
        var signature = Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + payload))).ToLowerInvariant();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["AppSettings:StripeWebhookSecret"] = secret })));
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Payment/webhook");
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        request.Headers.Add("Stripe-Signature", $"t={timestamp},v1={signature}");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ReceptionistStripeWebhook_RejectsInvalidSignatureWhenSecretIsConfigured()
    {
        const string secret = "whsec_serviceapp_test_secret";
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["AppSettings:StripeWebhookSecret"] = secret })));
        var client = factory.CreateClient();
        using var content = new StringContent("""{"id":"evt_invalid","object":"event","type":"customer.created","data":{"object":{"id":"cus_test","object":"customer"}}}""");
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        content.Headers.Add("Stripe-Signature", "t=1,v1=invalid");

        var response = await client.PostAsync("/api/billing/stripe-webhook", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("stripe_signature_invalid", json["error"]?.ToString());
    }

    [Fact]
    public async Task ReceptionistStripeWebhook_AcceptsValidSignedNonBillingEvent()
    {
        const string secret = "whsec_serviceapp_test_secret";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = """{"id":"evt_valid","object":"event","api_version":"2018-09-24","created":1538742675,"data":{"object":{"object":"foo","integer":42,"string":"Hello"}},"livemode":false,"pending_webhooks":0,"request":{"id":"req_test","idempotency_key":"key-test"},"type":"foo.created"}""";
        var signedPayload = timestamp + "." + payload;
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signedPayload));
        var signature = Convert.ToHexString(digest).ToLowerInvariant();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["AppSettings:StripeWebhookSecret"] = secret })));
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/billing/stripe-webhook");
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        request.Headers.Add("Stripe-Signature", $"t={timestamp},v1={signature}");

        var response = await client.SendAsync(request);

        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, responseBody);
    }

    [Fact]
    public async Task TwilioVoiceWebhook_HangsUpForDeprovisionedTenant()
    {
        const string authToken = "twilio-test-auth-token";
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Integrations:Twilio:AuthToken"] = authToken })));
        var client = factory.CreateClient();
        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            "deprovision-test-" + Guid.NewGuid().ToString("N"), "Test business", "Owner", "+34600111222", "en");
        tenant.PlanId = "free";
        tenant.SubscriptionStatus = "canceled";
        tenant.Config.Mode = "auto";
        ReceptionistStore.Instance.SaveTenant(tenant);

        var path = "/api/twilio/voice/" + tenant.TenantId;
        var url = client.BaseAddress!.GetLeftPart(UriPartial.Authority) + path;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Twilio-Signature", CreateTwilioGetSignature(url, authToken));
        var response = await client.SendAsync(request);
        var twiml = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<Hangup/>", twiml);
        Assert.DoesNotContain("<Connect>", twiml);
    }

    [Fact]
    public async Task TwilioVoiceWebhook_DoesNotForwardForIncompleteSubscription()
    {
        const string authToken = "twilio-test-auth-token";
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Integrations:Twilio:AuthToken"] = authToken })));
        var client = factory.CreateClient();
        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            "incomplete-call-test-" + Guid.NewGuid().ToString("N"), "Test business", "Owner", "+34600111228", "en");
        tenant.PlanId = "pro";
        tenant.SubscriptionStatus = "incomplete";
        tenant.PaidUntilUtc = null;
        tenant.PaymentFailed = false;
        tenant.Config.Mode = "manual";
        tenant.Config.TransferNumber = "+34600999999";
        ReceptionistStore.Instance.SaveTenant(tenant);

        var path = "/api/twilio/voice/" + tenant.TenantId;
        var url = client.BaseAddress!.GetLeftPart(UriPartial.Authority) + path;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Twilio-Signature", CreateTwilioGetSignature(url, authToken));
        var response = await client.SendAsync(request);
        var twiml = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<Hangup/>", twiml);
        Assert.DoesNotContain("<Dial>", twiml);
    }

    [Fact]
    public async Task TwilioVoiceWebhook_KeepsScheduledCancellationActiveUntilPaidThroughDate()
    {
        const string authToken = "twilio-test-auth-token";
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Integrations:Twilio:AuthToken"] = authToken })));
        var client = factory.CreateClient();
        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            "paid-through-test-" + Guid.NewGuid().ToString("N"), "Test business", "Owner", "+34600111223", "en");
        tenant.PlanId = "pro";
        tenant.SubscriptionStatus = "active";
        tenant.CancelAtPeriodEnd = true;
        tenant.PaymentFailed = false;
        tenant.MinutesUsed = 0;
        tenant.MinutesLimit = 300;
        tenant.PaidUntilUtc = DateTime.UtcNow.AddDays(2);
        tenant.Config.Mode = "auto";
        ReceptionistStore.Instance.SaveTenant(tenant);

        var path = "/api/twilio/voice/" + tenant.TenantId;
        var url = client.BaseAddress!.GetLeftPart(UriPartial.Authority) + path;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Twilio-Signature", CreateTwilioGetSignature(url, authToken));
        var response = await client.SendAsync(request);
        var twiml = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<Connect><Stream", twiml);
    }

    private static string CreateTwilioGetSignature(string url, string authToken)
    {
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(url)));
    }

    [Fact]
    public async Task TwilioStatusWebhook_RejectsInvalidSignatureWhenAuthTokenIsConfigured()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Integrations:Twilio:AuthToken"] = "twilio-test-auth-token" })));
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/receptionist/twilio/status");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["CallStatus"] = "completed" });
        request.Headers.Add("X-Twilio-Signature", "invalid");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ReceptionistStripeWebhook_DoesNotAcknowledgeWhenWebhookSecretIsMissing()
    {
        var client = _factory.CreateClient();
        using var content = new StringContent("""{"type":"invoice.paid","data":{"object":{}}}""");

        var response = await client.PostAsync("/api/billing/stripe-webhook", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("stripe_webhook_secret_not_configured", json["error"]?.ToString());
    }

    [Fact]
    public async Task TwilioStatusWebhook_RejectsCallbacksWithoutTenantAndCallIdentifiers()
    {
        var client = _factory.CreateClient();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["CallStatus"] = "completed"
        });

        var response = await client.PostAsync("/api/receptionist/twilio/status", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("missing_tenant_or_call_id", json["error"]?.ToString());
    }

    [Theory]
    [InlineData("{\"id\":\"11111111-1111-1111-1111-111111111111\"}")]
    [InlineData("{\"orderId\":\"11111111-1111-1111-1111-111111111111\"}")]
    public void ProviderOrderRequest_AcceptsLegacyIdAndCurrentOrderId(string payload)
    {
        var request = Newtonsoft.Json.JsonConvert.DeserializeObject<RoyalApps.Areas.API.Models.OrderRequestBase>(payload);
        Assert.NotNull(request);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), request.GetEffectiveOrderId());
    }

    [Fact]
    public void TwilioRouting_ResolvesOnlyOneUniqueDedicatedTenantNumber()
    {
        var tenant = new ReceptionistTenantRecord
        {
            TenantId = "tenant-a",
            TwilioNumber = "+1 (555) 000-1111"
        };

        Assert.Equal(tenant, ReceptionistStore.ResolveUniquePhoneNumberMatch(
            new[] { tenant }, "+15550001111"));
    }

    [Fact]
    public void TwilioRouting_NeverMapsSharedServiceAppIngressNumberToSingleTenant()
    {
        var tenant = new ReceptionistTenantRecord
        {
            TenantId = "tenant-a",
            TwilioNumber = ReceptionistStore.DefaultTwilioNumber()
        };

        Assert.Null(ReceptionistStore.ResolveUniquePhoneNumberMatch(
            new[] { tenant }, ReceptionistStore.DefaultTwilioNumber()));
    }

    [Fact]
    public void TwilioRouting_UsesUniqueForwardedBusinessNumberWhenTwilioNumberIsShared()
    {
        var tenant = new ReceptionistTenantRecord
        {
            TenantId = "tenant-a",
            TwilioNumber = "+15559990000",
            Config = new ReceptionistConfigDto { TransferNumber = "+34 600 111 222" }
        };
        var other = new ReceptionistTenantRecord
        {
            TenantId = "tenant-b",
            TwilioNumber = "+15559990000",
            Config = new ReceptionistConfigDto { TransferNumber = "+34 600 333 444" }
        };

        Assert.Equal(tenant, ReceptionistStore.ResolveUniquePhoneNumberMatch(
            new[] { tenant, other }, "+34600111222"));
        Assert.Null(ReceptionistStore.ResolveUniquePhoneNumberMatch(
            new[] { tenant, other }, "+15559990000"));
    }

    [Fact]
    public void TwilioRouting_RejectsSharedOrAmbiguousNumbersInsteadOfChoosingLatestTenant()
    {
        var first = new ReceptionistTenantRecord { TenantId = "tenant-a", TwilioNumber = "+15550001111" };
        var second = new ReceptionistTenantRecord { TenantId = "tenant-b", TwilioNumber = "+15550001111" };

        Assert.Null(ReceptionistStore.ResolveUniquePhoneNumberMatch(
            new[] { first, second }, "+15550001111"));
        Assert.Null(ReceptionistStore.ResolveUniquePhoneNumberMatch(
            new[] { first }, "+15550002222"));
    }

    [Fact]
    public async Task ReceptionistBilling_RejectsOverlappingPurchaseWhilePrepaidPlanIsActive()
    {
        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            "overlap-plan-test-" + Guid.NewGuid().ToString("N"), "Test business", "Owner", "+34600111227", "en");
        tenant.PlanId = "pro";
        tenant.SubscriptionStatus = "active";
        tenant.HasNativeOneOffPlan = true;
        tenant.PaidUntilUtc = DateTime.UtcNow.AddDays(10);
        tenant.MinutesUsed = 0;
        tenant.MinutesLimit = 300;
        ReceptionistStore.Instance.SaveTenant(tenant);

        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenant.TenantId}/billing/subscribe-native");
        request.Headers.Add("x-api-key", tenant.ApiKey);
        request.Content = new StringContent("""{"plan":"pro","country":"BR"}""", Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task ReceptionistPixCheckout_RejectsMissingPayerDetailsBeforeCallingStripe()
    {
        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            "pix-validation-test-" + Guid.NewGuid().ToString("N"), "Test business", "Owner", "+34600111226", "pt-BR");
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenant.TenantId}/billing/pix");
        request.Headers.Add("x-api-key", tenant.ApiKey);
        request.Content = new StringContent("""{"plan":"pro","country":"BR"}""", Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("pix_payer_or_plan_invalid", json["error"]?.ToString());
    }

    [Fact]
    public async Task ReceptionistVerifyPayment_RejectsPlanOnlyRequestWithoutStripeReference()
    {
        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            "verify-payment-test-" + Guid.NewGuid().ToString("N"), "Test business", "Owner", "+34600111224", "en");
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenant.TenantId}/billing/verify");
        request.Headers.Add("x-api-key", tenant.ApiKey);
        request.Content = new StringContent("""{"plan":"pro","country":"BR"}""", Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("free", ReceptionistStore.Instance.GetTenant(tenant.TenantId).PlanId);
    }

    [Fact]
    public async Task ReceptionistCancelSubscription_SchedulesNativePaymentExpiryWithoutCallingStripeSubscriptionApi()
    {
        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            "cancel-native-test-" + Guid.NewGuid().ToString("N"), "Test business", "Owner", "+34600111225", "en");
        tenant.PlanId = "pro";
        tenant.SubscriptionStatus = "active";
        tenant.PaidUntilUtc = DateTime.UtcNow.AddDays(10);
        tenant.HasNativeOneOffPlan = true;
        tenant.ProcessedStripePaymentIntentIds = new List<string> { "pi_native_paid" };
        ReceptionistStore.Instance.SaveTenant(tenant);

        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenant.TenantId}/billing/cancel");
        request.Headers.Add("x-api-key", tenant.ApiKey);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await client.SendAsync(request);
        var json = JObject.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(true, json["cancelAtPeriodEnd"]?.ToObject<bool>());
        Assert.True(ReceptionistStore.Instance.GetTenant(tenant.TenantId).CancelAtPeriodEnd);
    }

    [Fact]
    public void ReceptionistCancellation_DoesNotDeprovisionBeforePaidPeriodEnds()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "active",
            CancelAtPeriodEnd = true,
            PaidUntilUtc = DateTime.UtcNow.AddDays(2)
        };

        Assert.False(tenant.IsDeprovisioningDue(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistCancellation_DeprovisionsAfterPaidPeriodAndPreservesPreferences()
    {
        var tenant = new ReceptionistTenantRecord
        {
            TenantId = "tenant-1",
            PlanId = "pro",
            SubscriptionStatus = "active",
            CancelAtPeriodEnd = true,
            PaidUntilUtc = DateTime.UtcNow.AddMinutes(-1),
            TwilioNumber = "+15550000000",
            Config = new ReceptionistConfigDto
            {
                Mode = "auto",
                TransferNumber = "+15551111111",
                BookingEnabled = true,
                SmsConfirmation = true,
                WhatsappSummaries = true,
                PushNotifications = true
            }
        };

        Assert.True(tenant.IsDeprovisioningDue(DateTime.UtcNow));
        tenant.ApplyDeprovisioning();
        tenant.ApplyDeprovisioning();

        Assert.Equal("free", tenant.PlanId);
        Assert.Equal("auto", tenant.Config.Mode);
        Assert.Equal("+15551111111", tenant.Config.TransferNumber);
        Assert.True(tenant.Config.BookingEnabled);
        Assert.True(tenant.Config.SmsConfirmation);
        Assert.True(tenant.Config.WhatsappSummaries);
        Assert.True(tenant.Config.PushNotifications);
        Assert.Equal("+15550000000", tenant.TwilioNumber);
        Assert.False(tenant.IsDeprovisioningDue(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistPaymentFailure_KeepsAccessUntilPaidPeriodEnds()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "past_due",
            PaymentFailed = false,
            PaidUntilUtc = DateTime.UtcNow.AddHours(12)
        };

        Assert.False(tenant.IsDeprovisioningDue(DateTime.UtcNow));
        tenant.PaidUntilUtc = DateTime.UtcNow.AddMinutes(-1);
        Assert.True(tenant.IsDeprovisioningDue(DateTime.UtcNow));
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("incomplete_expired")]
    [InlineData("unpaid")]
    [InlineData("canceled")]
    [InlineData("paused")]
    public void ReceptionistEntitlement_RejectsNonActiveStripeStatuses(string status)
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = status,
            PaymentFailed = false,
            MinutesUsed = 0,
            MinutesLimit = 300,
            PaidUntilUtc = DateTime.UtcNow.AddDays(3)
        };

        Assert.False(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistPaymentFailure_PreservesAlreadyPaidAccessUntilExpiry()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "past_due",
            PaymentFailed = false,
            MinutesUsed = 0,
            MinutesLimit = 300,
            PaidUntilUtc = DateTime.UtcNow.AddHours(6)
        };

        tenant.ApplyPaymentFailure(DateTime.UtcNow);
        Assert.False(tenant.PaymentFailed);
        Assert.True(tenant.HasActiveEntitlement(DateTime.UtcNow));

        tenant.PaidUntilUtc = DateTime.UtcNow.AddSeconds(-1);
        tenant.ApplyPaymentFailure(DateTime.UtcNow);
        Assert.True(tenant.PaymentFailed);
        Assert.False(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistEntitlement_ActiveSubscriptionRequiresPaidThroughDate()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "active",
            MinutesUsed = 0,
            MinutesLimit = 300
        };

        Assert.False(tenant.HasActiveEntitlement(DateTime.UtcNow));
        tenant.PaidUntilUtc = DateTime.UtcNow.AddHours(1);
        Assert.True(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public void ReceptionistEntitlement_UnknownOrMissingStripeStatusFailsClosed(string status)
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = status,
            PaidUntilUtc = null,
            PaymentFailed = false,
            MinutesUsed = 0,
            MinutesLimit = 300
        };

        Assert.False(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistEntitlement_PastDueRequiresUnexpiredPaidThroughDate()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "past_due",
            MinutesUsed = 0,
            MinutesLimit = 300
        };

        Assert.False(tenant.HasActiveEntitlement(DateTime.UtcNow));
        tenant.PaidUntilUtc = DateTime.UtcNow.AddHours(1);
        Assert.True(tenant.HasActiveEntitlement(DateTime.UtcNow));
        tenant.PaidUntilUtc = DateTime.UtcNow.AddSeconds(-1);
        Assert.False(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistStripeEvents_IgnoreOldSubscriptionAfterNewSubscriptionIsActive()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "active",
            StripeSubscriptionId = "sub_new"
        };

        Assert.False(tenant.CanApplyStripeSubscriptionEvent("sub_old"));
        Assert.True(tenant.CanApplyStripeSubscriptionEvent("sub_new"));
    }

    [Fact]
    public void ReceptionistStripeEvents_IgnoreOldRecurringSubscriptionWhileNativePlanIsActive()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "active",
            StripeSubscriptionId = "sub_previous",
            HasNativeOneOffPlan = true
        };

        Assert.False(tenant.CanApplyStripeSubscriptionEvent("sub_previous"));
        Assert.True(tenant.CanApplyStripeSubscriptionEvent("sub_new"));
    }

    [Fact]
    public void ReceptionistStripeEvents_AllowSameSubscriptionToRecoverFromPastDue()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "free",
            SubscriptionStatus = "past_due",
            StripeSubscriptionId = "sub_recover"
        };

        Assert.True(tenant.CanApplyStripeSubscriptionEvent("sub_recover"));
    }

    [Fact]
    public void ReceptionistStripeEvents_AllowNewSubscriptionAfterOldPlanWasDeprovisioned()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "free",
            SubscriptionStatus = "canceled",
            StripeSubscriptionId = "sub_old"
        };

        Assert.True(tenant.CanApplyStripeSubscriptionEvent("sub_new"));
        Assert.False(tenant.CanApplyStripeSubscriptionEvent("sub_old"));
    }

    [Fact]
    public void ReceptionistSubscriptionWebhook_DoesNotOverrideNativePlanWithoutStoredSubscriptionId()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            HasNativeOneOffPlan = true,
            StripeSubscriptionId = null,
            SubscriptionStatus = "active",
            PaidUntilUtc = DateTime.UtcNow.AddDays(10)
        };

        Assert.False(tenant.CanApplyStripeSubscriptionEvent("sub_stale"));
        tenant.ApplyDeprovisioning();
        Assert.True(tenant.CanApplyStripeSubscriptionEvent("sub_new"));
    }

    [Fact]
    public void ReceptionistPaymentIntentWebhook_IsIdempotentAfterOriginalPaidPeriodExpires()
    {
        var tenant = new ReceptionistTenantRecord
        {
            StripeSubscriptionId = "pi_already_applied",
            PlanId = "free",
            SubscriptionStatus = "canceled",
            PaidUntilUtc = DateTime.UtcNow.AddDays(-1)
        };

        Assert.False(tenant.TryMarkPaymentIntentApplied("pi_already_applied"));
        Assert.Equal("free", tenant.PlanId);
        Assert.Equal("canceled", tenant.SubscriptionStatus);
        Assert.True(tenant.TryMarkPaymentIntentApplied("pi_new_payment"));
        Assert.Equal("pi_already_applied", tenant.StripeSubscriptionId);
        Assert.Contains("pi_new_payment", tenant.ProcessedStripePaymentIntentIds);
        Assert.Equal("active", tenant.SubscriptionStatus);
        Assert.False(tenant.CancelAtPeriodEnd);
    }

    [Fact]
    public void ReceptionistPaymentIntentWebhook_RemembersOldPaymentAfterSubscriptionIdChanges()
    {
        var tenant = new ReceptionistTenantRecord
        {
            StripeSubscriptionId = "sub_current",
            ProcessedStripePaymentIntentIds = new List<string> { "pi_old_success" },
            PlanId = "pro",
            SubscriptionStatus = "active"
        };

        Assert.False(tenant.TryMarkPaymentIntentApplied("pi_old_success"));
        Assert.Equal("sub_current", tenant.StripeSubscriptionId);
        Assert.True(tenant.TryMarkPaymentIntentApplied("pi_new_success"));
        Assert.Equal("sub_current", tenant.StripeSubscriptionId);
        Assert.Contains("pi_new_success", tenant.ProcessedStripePaymentIntentIds);
    }

    [Fact]
    public void ReceptionistPaymentRecovery_RestoresEntitlementWithoutLosingAutoMode()
    {
        var tenant = new ReceptionistTenantRecord
        {
            StripeSubscriptionId = "pi_old",
            PlanId = "pro",
            SubscriptionStatus = "past_due",
            PaymentFailed = true,
            MinutesUsed = 20,
            MinutesLimit = 300,
            PaidUntilUtc = DateTime.UtcNow.AddMinutes(-1),
            Config = new ReceptionistConfigDto { Mode = "auto", SmsConfirmation = true }
        };

        Assert.True(tenant.TryMarkPaymentIntentApplied("pi_new"));
        tenant.PaidUntilUtc = DateTime.UtcNow.AddMonths(1);
        Assert.Equal("auto", tenant.Config.Mode);
        Assert.True(tenant.Config.SmsConfirmation);
        Assert.True(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistEntitlement_AllowsReactivatedPaidSubscription()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "active",
            CancelAtPeriodEnd = false,
            PaymentFailed = false,
            MinutesUsed = 0,
            MinutesLimit = 300,
            PaidUntilUtc = DateTime.UtcNow.AddMonths(1)
        };

        Assert.True(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistDeprovisioning_FailsClosedForScheduledCancellationWithoutPaidThroughDate()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "active",
            CancelAtPeriodEnd = true,
            PaidUntilUtc = null
        };

        Assert.True(tenant.IsDeprovisioningDue(DateTime.UtcNow));
        Assert.False(tenant.HasActiveEntitlement(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistDeprovisioning_ExpiresNativeOneOffPlanWithoutExplicitCancellation()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "active",
            HasNativeOneOffPlan = true,
            CancelAtPeriodEnd = false,
            PaidUntilUtc = DateTime.UtcNow.AddSeconds(-1)
        };

        Assert.True(tenant.IsDeprovisioningDue(DateTime.UtcNow));
    }

    [Fact]
    public void ReceptionistCancellation_TerminalStripeStatusTriggersImmediateDeprovisioning()
    {
        var tenant = new ReceptionistTenantRecord
        {
            PlanId = "pro",
            SubscriptionStatus = "canceled",
            CancelAtPeriodEnd = false,
            PaidUntilUtc = DateTime.UtcNow.AddDays(5)
        };

        Assert.True(tenant.IsDeprovisioningDue(DateTime.UtcNow));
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
