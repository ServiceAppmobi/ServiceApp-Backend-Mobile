using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Receptionist;
using RoyalApps.Areas.API.Filters;

namespace RoyalApps.Areas.API;

[AllowAnonymous]
public class ReceptionistController : ApiControllerBase
{
    private Stripe.StripeClient CreateStripeClient()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var key = cfg["AppSettings:StripeSecretKey"]
            ?? cfg["Stripe:SecretKey"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripeSecretKey")
            ?? Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(key) || key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("StripeSecretKey is not configured.");
        return new Stripe.StripeClient(key.Trim());
    }

    private string GetStripePublishableKey()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        return cfg["AppSettings:StripePublishableKey"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripePublishableKey")
            ?? Environment.GetEnvironmentVariable("STRIPE_PUBLISHABLE_KEY")
            ?? string.Empty;
    }

    private static string GenerateApiKey()
    {
        var bytes = new byte[24];
        RandomNumberGenerator.Fill(bytes);
        return "rcp_" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static ReceptionistTenantInfoDto ToTenantInfo(ReceptionistTenantRecord t)
    {
        var number = string.IsNullOrWhiteSpace(t.TwilioNumber) ? ReceptionistStore.DefaultTwilioNumber() : t.TwilioNumber;
        return new ReceptionistTenantInfoDto
        {
            Id = t.TenantId,
            ApiKey = t.ApiKey,
            Config = t.Config ?? ReceptionistConfigDto.CreateDefault(),
            Phones = new List<ReceptionistPhoneDto>
            {
                new()
                {
                    Id = t.TenantId,
                    PhoneNumber = number,
                    Country = t.Country ?? "US",
                    Status = "active"
                }
            }
        };
    }

    [HttpPost]
    [Route("/api/tenants/provision")]
    public IActionResult ProvisionTenant([FromBody] ReceptionistProvisionRequest req)
    {
        if (req == null) return BadRequest(new { error = "Request body is required." });
        var ownerId = !string.IsNullOrWhiteSpace(UserId)
            ? UserId
            : (!string.IsNullOrWhiteSpace(req.UserId) ? req.UserId.Trim() : Guid.NewGuid().ToString("N"));

        var existing = ReceptionistStore.Instance.GetTenantByOwner(ownerId);
        if (existing != null)
            return Ok(ToTenantInfo(existing));

        var cfg = ReceptionistConfigDto.CreateDefault();
        if (!string.IsNullOrWhiteSpace(req.BusinessName)) cfg.BusinessName = req.BusinessName;
        if (!string.IsNullOrWhiteSpace(req.OwnerName)) cfg.OwnerName = req.OwnerName;
        if (!string.IsNullOrWhiteSpace(req.Phone)) cfg.TransferNumber = req.Phone;
        if (!string.IsNullOrWhiteSpace(req.Language)) cfg.VoiceLanguage = req.Language;

        var tenant = new ReceptionistTenantRecord
        {
            TenantId = Guid.NewGuid().ToString("N"),
            OwnerUserId = ownerId,
            ApiKey = GenerateApiKey(),
            TwilioNumber = ReceptionistStore.DefaultTwilioNumber(),
            PlanId = "free",
            MinutesUsed = 0,
            MinutesLimit = 0,
            Country = req.Country,
            CreatedAtUtc = DateTime.UtcNow,
            Config = cfg
        };
        ReceptionistStore.Instance.SaveTenant(tenant);
        return Ok(ToTenantInfo(tenant));
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}")]
    [ReceptionistTenantAuthorize]
    public IActionResult GetTenant([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        return Ok(ToTenantInfo(tenant));
    }

    [HttpPut]
    [Route("/api/tenants/{tenantId}/config")]
    [ReceptionistTenantAuthorize]
    public IActionResult SaveConfig([FromRoute] string tenantId, [FromBody] ReceptionistConfigDto config)
    {
        if (config == null) return BadRequest(new { error = "Config is required." });
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        tenant.Config = config;
        ReceptionistStore.Instance.SaveTenant(tenant);
        return Ok(tenant.Config);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/push-token")]
    [ReceptionistTenantAuthorize]
    public IActionResult RegisterPushToken([FromRoute] string tenantId, [FromBody] ReceptionistPushTokenRequest req)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.Token))
            return BadRequest(new { error = "Token is required." });
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (string.Equals(req.Platform, "android", StringComparison.OrdinalIgnoreCase))
            tenant.FcmToken = req.Token.Trim();
        else
            tenant.ApnsToken = req.Token.Trim();
        ReceptionistStore.Instance.SaveTenant(tenant);
        return Ok(new { tenantId, registered = true });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/voices")]
    [ReceptionistTenantAuthorize]
    public IActionResult ListVoices([FromRoute] string tenantId)
    {
        return Ok(ReceptionistStore.CuratedVoices);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/live-token")]
    [ReceptionistTenantAuthorize]
    public async Task<IActionResult> CreateLiveToken([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        var token = await GeminiLiveHelper.CreateEphemeralTokenAsync(tenant.Config ?? ReceptionistConfigDto.CreateDefault());
        return Ok(token);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/voice-preview")]
    [ReceptionistTenantAuthorize]
    public async Task<IActionResult> VoicePreview([FromRoute] string tenantId, [FromBody] ReceptionistVoicePreviewRequest req)
    {
        var voice = string.IsNullOrWhiteSpace(req?.VoiceName) ? "Aoede" : req.VoiceName.Trim();
        var lang = string.IsNullOrWhiteSpace(req?.Language) ? "en-US" : req.Language.Trim();
        var text = string.IsNullOrWhiteSpace(req?.Text) ? GeminiLiveHelper.StandardGreeting(lang) : req.Text.Trim();
        var wav = await GeminiLiveHelper.SynthesizePreviewWavAsync(voice, lang, text);
        return File(wav, "audio/wav", "preview.wav");
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/calls")]
    [ReceptionistTenantAuthorize]
    public IActionResult ListCalls([FromRoute] string tenantId)
    {
        return Ok(ReceptionistStore.Instance.ListCalls(tenantId));
    }

    [HttpPut]
    [HttpPatch]
    [Route("/api/tenants/{tenantId}/calls/{callId}")]
    [ReceptionistTenantAuthorize]
    public IActionResult UpdateCallStatus([FromRoute] string tenantId, [FromRoute] string callId, [FromBody] ReceptionistUpdateCallStatusRequest req)
    {
        var ok = ReceptionistStore.Instance.UpdateCallStatus(tenantId, callId, req?.Status ?? "reviewed");
        return ok ? Ok(new { tenantId, callId, status = req?.Status }) : NotFound();
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/bookings")]
    [ReceptionistTenantAuthorize]
    public IActionResult ListBookings([FromRoute] string tenantId)
    {
        return Ok(ReceptionistStore.Instance.ListBookings(tenantId));
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/forwarding")]
    [ReceptionistTenantAuthorize]
    public IActionResult GetForwarding([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        var number = string.IsNullOrWhiteSpace(tenant.TwilioNumber) ? ReceptionistStore.DefaultTwilioNumber() : tenant.TwilioNumber;
        return Ok(new ReceptionistForwardingDto
        {
            ForwardingNumber = number,
            CodeWhenNoAnswer = $"*61*{number}#",
            CodeAlways = $"*21*{number}#",
            DisableCode = "##21#"
        });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/forwarding/verify")]
    [ReceptionistTenantAuthorize]
    public IActionResult VerifyForwarding([FromRoute] string tenantId, [FromQuery] string since = null)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        var calls = ReceptionistStore.Instance.ListCalls(tenantId, 5);
        var verified = calls != null && calls.Count > 0;
        return Ok(new { tenantId, verified, since });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/calendar/google/url")]
    [ReceptionistTenantAuthorize]
    public IActionResult GetGoogleCalendarUrl([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, url = string.Empty });
    }

    [HttpGet]
    [Route("/api/billing/plans")]
    public IActionResult ListPlans([FromQuery] string country = null)
    {
        var plans = ReceptionistStore.PlansForCountry(country);
        return Ok(plans);
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/billing/usage")]
    [ReceptionistTenantAuthorize]
    public IActionResult GetUsage([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        var minutesLeft = Math.Max(0, tenant.MinutesLimit - tenant.MinutesUsed);
        var allowed = !string.Equals(tenant.PlanId, "free", StringComparison.OrdinalIgnoreCase)
            && !tenant.PaymentFailed
            && minutesLeft > 0;
        return Ok(new ReceptionistUsageDto
        {
            Allowed = allowed,
            Reason = allowed ? "ok" : "subscription_required",
            Plan = tenant.PlanId ?? "free",
            MinutesUsed = tenant.MinutesUsed,
            MinutesLeft = minutesLeft,
            Upgraded = !string.Equals(tenant.PlanId, "free", StringComparison.OrdinalIgnoreCase),
            PaymentFailed = tenant.PaymentFailed,
            SubscriptionStatus = tenant.SubscriptionStatus ?? "inactive",
            PaidUntilUtc = tenant.PaidUntilUtc,
            CancelAtPeriodEnd = tenant.CancelAtPeriodEnd,
            Country = tenant.Country,
            Region = tenant.Region
        });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/subscribe-native")]
    [ReceptionistTenantAuthorize]
    public async Task<IActionResult> SubscribeNative([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        var plan = ReceptionistStore.FindPlan(req?.Plan ?? "starter", req?.Country)
            ?? ReceptionistStore.PlansForCountry(req?.Country).First();
        var client = CreateStripeClient();

        var customerService = new Stripe.CustomerService(client);
        var customer = await customerService.CreateAsync(new Stripe.CustomerCreateOptions
        {
            Email = string.IsNullOrWhiteSpace(req?.Email) ? null : req.Email.Trim(),
            Name = $"Tenant {tenantId}",
            Metadata = new Dictionary<string, string> { ["tenant_id"] = tenantId }
        }, cancellationToken: ct);

        var intentService = new Stripe.PaymentIntentService(client);
        var intent = await intentService.CreateAsync(new Stripe.PaymentIntentCreateOptions
        {
            Amount = plan.AmountMinor,
            Currency = plan.Currency,
            Customer = customer.Id,
            Description = $"ServiceApp AI Receptionist - {plan.Name} ({plan.Minutes} min/mo)",
            AutomaticPaymentMethods = new Stripe.PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true },
            Metadata = new Dictionary<string, string>
            {
                ["purpose"] = "receptionist_subscription",
                ["tenant_id"] = tenantId,
                ["plan_id"] = plan.Id
            }
        }, cancellationToken: ct);

        var ephemeralKeySecret = string.Empty;
        try
        {
            var ephService = new Stripe.EphemeralKeyService(client);
            var eph = await ephService.CreateAsync(new Stripe.EphemeralKeyCreateOptions
            {
                Customer = customer.Id,
                StripeVersion = "2024-06-20"
            }, cancellationToken: ct);
            ephemeralKeySecret = eph.Secret ?? string.Empty;
        }
        catch
        {
            ephemeralKeySecret = string.Empty;
        }

        return Ok(new
        {
            tenantId,
            planId = plan.Id,
            clientSecret = intent.ClientSecret,
            paymentIntentId = intent.Id,
            customerId = customer.Id,
            ephemeralKeySecret,
            publishableKey = GetStripePublishableKey(),
            amountMinor = plan.AmountMinor,
            currency = plan.Currency.ToUpperInvariant()
        });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/checkout")]
    [ReceptionistTenantAuthorize]
    public async Task<IActionResult> CreateCheckout([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        var plan = ReceptionistStore.FindPlan(req?.Plan ?? "starter", req?.Country)
            ?? ReceptionistStore.PlansForCountry(req?.Country).First();
        var client = CreateStripeClient();

        var sessionService = new Stripe.Checkout.SessionService(client);
        var session = await sessionService.CreateAsync(new Stripe.Checkout.SessionCreateOptions
        {
            Mode = "subscription",
            CustomerEmail = string.IsNullOrWhiteSpace(req?.Email) ? null : req.Email.Trim(),
            SuccessUrl = "https://api-mobile-eu.propertiesplatform.com/health?checkout=success",
            CancelUrl = "https://api-mobile-eu.propertiesplatform.com/health?checkout=cancel",
            LineItems = new List<Stripe.Checkout.SessionLineItemOptions>
            {
                new()
                {
                    Quantity = 1,
                    Price = plan.StripePriceId
                }
            },
            Metadata = new Dictionary<string, string>
            {
                ["tenant_id"] = tenantId,
                ["plan_id"] = plan.Id
            }
        }, cancellationToken: ct);

        return Ok(new { tenantId, planId = plan.Id, sessionId = session.Id, url = session.Url });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/pix")]
    [ReceptionistTenantAuthorize]
    public IActionResult CreatePix([FromRoute] string tenantId, [FromBody] ReceptionistPixRequest req)
    {
        return Ok(new { tenantId, plan = req?.Plan });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/verify")]
    [ReceptionistTenantAuthorize]
    public IActionResult VerifyPayment([FromRoute] string tenantId, [FromBody] ReceptionistVerifyPaymentRequest req)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant != null && !string.IsNullOrWhiteSpace(req?.Plan))
        {
            var plan = ReceptionistStore.FindPlan(req.Plan, req.Country);
            if (plan != null)
            {
                tenant.PlanId = plan.Id;
                tenant.MinutesLimit = plan.Minutes;
                tenant.SubscriptionStatus = "active";
                tenant.PaymentFailed = false;
                tenant.PaidUntilUtc = DateTime.UtcNow.AddMonths(1);
                ReceptionistStore.Instance.SaveTenant(tenant);
            }
        }
        return Ok(new { tenantId, verified = true });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/cancel")]
    [ReceptionistTenantAuthorize]
    public IActionResult CancelSubscription([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant != null)
        {
            tenant.CancelAtPeriodEnd = true;
            ReceptionistStore.Instance.SaveTenant(tenant);
        }
        return Ok(new { tenantId, cancelled = true });
    }

    [HttpPost]
    [Route("/api/billing/webhook")]
    public IActionResult StripeWebhook()
    {
        return Ok(new { received = true });
    }

    [HttpPost]
    [Route("/api/twilio/voice")]
    [Route("/api/twilio/voice/{tenantId}")]
    public IActionResult TwilioVoiceWebhook([FromRoute] string tenantId = null)
    {
        var host = Request.Host.Value;
        var wsUrl = $"wss://{host}/Areas/api/Receptionist/TwilioMediaStreamHandler.ashx" +
            (string.IsNullOrWhiteSpace(tenantId) ? string.Empty : $"?tenantId={Uri.EscapeDataString(tenantId)}");
        var twiml = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response><Connect><Stream url=\"{wsUrl}\" /></Connect></Response>";
        return Content(twiml, "application/xml");
    }

    [HttpPost]
    [Route("/api/twilio/status")]
    public IActionResult TwilioStatusWebhook()
    {
        return Ok(new { received = true });
    }
}
