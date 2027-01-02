using System.Security.Cryptography;
using System.Text;
using RoyalApps.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.Extensions;
using Newtonsoft.Json.Linq;
using RoyalApps.Areas.api.Receptionist;

namespace RoyalApps.Areas.API;

[AllowAnonymous]
public class ReceptionistController : ApiControllerBase
{
    private Stripe.StripeClient CreateStripeClient()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        // Reuse the existing mobile WebService Stripe configuration.
        // This is the established ServiceApp S.L. Stripe account for mobile services.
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
        // Accept the same established key names used by the mobile Presupuesto payment flow.
        // Prefer the configured ServiceApp account key; never fall back to an app-bundled key.
        var candidates = new[]
        {
            cfg["AppSettings:Stripe_Publishable_Key"],
            cfg["AppSettings:StripePublishableKey"],
            cfg["Stripe_Publishable_Key"],
            cfg["StripePublishableKey"],
            cfg["Stripe:PublishableKey"],
            Environment.GetEnvironmentVariable("AppSettings__Stripe_Publishable_Key"),
            Environment.GetEnvironmentVariable("AppSettings__StripePublishableKey"),
            Environment.GetEnvironmentVariable("Stripe_Publishable_Key"),
            Environment.GetEnvironmentVariable("StripePublishableKey"),
            Environment.GetEnvironmentVariable("STRIPE_PUBLISHABLE_KEY")
        };
        return candidates.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim()
            ?? string.Empty;
    }

    private static bool IsPaidSubscriptionStatus(string status) => string.Equals(status, "active", StringComparison.OrdinalIgnoreCase);

    private static bool SubscriptionBelongsToTenant(ReceptionistTenantRecord tenant, Stripe.Subscription subscription) =>
        tenant != null && subscription != null && !string.IsNullOrWhiteSpace(tenant.StripeCustomerId)
        && tenant.StripeCustomerId == subscription.CustomerId && tenant.StripeSubscriptionId == subscription.Id
        && (subscription.Metadata == null || !subscription.Metadata.TryGetValue("tenant_id", out var owner) || owner == tenant.TenantId);

    public static bool PaidSubscription(Stripe.Subscription subscription, string priceId, string currency) =>
        subscription != null && IsPaidSubscriptionStatus(subscription.Status)
        && subscription.Items?.Data?.Count == 1 && subscription.Items.Data[0].Price?.Id == priceId
        && subscription.LatestInvoice?.Status == "paid" && subscription.LatestInvoice.AmountPaid > 0
        && subscription.LatestInvoice.AmountPaid == subscription.LatestInvoice.AmountDue
        && subscription.LatestInvoice.PaymentIntent?.CustomerId == subscription.CustomerId
        && AcceptancePayments.Captured(subscription.LatestInvoice.PaymentIntent, subscription.LatestInvoice.AmountPaid, currency)
        && string.Equals(subscription.LatestInvoice.Currency, currency, StringComparison.OrdinalIgnoreCase)
        && subscription.CurrentPeriodEnd > DateTime.UtcNow;

    // Private tenant routes accept the authenticated owner or the tenant's
    // high-entropy secret, not a caller-supplied tenant ID/device user ID alone.
    private bool TenantAuthorized(ReceptionistTenantRecord tenant)
    {
        if (tenant == null) return false;
        if (User.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(UserId) && UserId == tenant.OwnerUserId) return true;
        var supplied = Request.Headers["x-api-key"].ToString();
        return !string.IsNullOrWhiteSpace(supplied) && !string.IsNullOrWhiteSpace(tenant.ApiKey)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(tenant.ApiKey));
    }

    private static bool HasEntitlement(ReceptionistTenantRecord tenant) => ReceptionistMediaAccess.HasEntitlement(tenant);

    private static void ApplySubscriptionState(string tenantId, Stripe.Subscription subscription)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || subscription == null) return;
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (!SubscriptionBelongsToTenant(tenant, subscription)) return;

        var priceId = subscription.Items?.Data?.FirstOrDefault()?.Price?.Id;
        var plan = ReceptionistStore.FindPlanByPriceId(priceId);
        tenant.StripeCustomerId = subscription.CustomerId ?? tenant.StripeCustomerId;
        tenant.StripeSubscriptionId = subscription.Id;
        tenant.StripePriceId = priceId ?? tenant.StripePriceId;
        tenant.SubscriptionStatus = subscription.Status;
        tenant.CurrentPeriodEndUtc = subscription.CurrentPeriodEnd == default
            ? tenant.CurrentPeriodEndUtc : subscription.CurrentPeriodEnd;
        tenant.CancelAtPeriodEnd = subscription.CancelAtPeriodEnd;

        if (plan != null && PaidSubscription(subscription, priceId, plan.Currency))
        {
            if (plan != null)
            {
                tenant.PlanId = plan.Id;
                tenant.MinutesLimit = plan.Minutes;
            }
            tenant.PaidUntilUtc = tenant.CurrentPeriodEndUtc;
            tenant.PaymentFailed = false;
        }
        else if (string.Equals(subscription.Status, "canceled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subscription.Status, "unpaid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subscription.Status, "incomplete_expired", StringComparison.OrdinalIgnoreCase))
        {
            tenant.PlanId = "free";
            tenant.MinutesLimit = 0;
            tenant.PaymentFailed = true;
            tenant.CancelAtPeriodEnd = false;
        }
        else if (string.Equals(subscription.Status, "past_due", StringComparison.OrdinalIgnoreCase)
            || string.Equals(subscription.Status, "paused", StringComparison.OrdinalIgnoreCase))
        {
            tenant.PaymentFailed = true;
        }
        else
        {
            // Incomplete, trialing or active with an unpaid/unknown invoice is
            // never a verified payment. Do not extend the paid period.
            tenant.PaymentFailed = true;
        }

        ReceptionistStore.Instance.SaveTenant(tenant);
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
        var authenticated = User.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(UserId);
        var ownerId = authenticated ? UserId : req.UserId?.Trim();
        if (string.IsNullOrWhiteSpace(ownerId)) return Unauthorized();
        var existing = ReceptionistStore.Instance.GetTenantByOwner(ownerId);
        if (existing != null) return TenantAuthorized(existing) ? Ok(ToTenantInfo(existing)) : Unauthorized();
        if (!authenticated) return Unauthorized();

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
    public IActionResult GetTenant([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        return Ok(ToTenantInfo(tenant));
    }

    [HttpPut]
    [Route("/api/tenants/{tenantId}/config")]
    public IActionResult SaveConfig([FromRoute] string tenantId, [FromBody] ReceptionistConfigDto config)
    {
        if (config == null) return BadRequest(new { error = "Config is required." });
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        tenant.Config = config;
        ReceptionistStore.Instance.SaveTenant(tenant);
        return Ok(tenant.Config);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/push-token")]
    public IActionResult RegisterPushToken([FromRoute] string tenantId, [FromBody] ReceptionistPushTokenRequest req)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.Token))
            return BadRequest(new { error = "Token is required." });
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        if (string.Equals(req.Platform, "android", StringComparison.OrdinalIgnoreCase))
            tenant.FcmToken = req.Token.Trim();
        else
            tenant.ApnsToken = req.Token.Trim();
        ReceptionistStore.Instance.SaveTenant(tenant);
        return Ok(new { tenantId, registered = true });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/voices")]
    public IActionResult ListVoices([FromRoute] string tenantId)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
        return Ok(ReceptionistStore.CuratedVoices);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/live-token")]
    public async Task<IActionResult> CreateLiveToken([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        if (!HasEntitlement(tenant)) return StatusCode(402, new { error = "A paid AI Receptionist subscription is required." });
        var token = await GeminiLiveHelper.CreateEphemeralTokenAsync(tenant.Config ?? ReceptionistConfigDto.CreateDefault());
        return Ok(token);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/voice-preview")]
    public async Task<IActionResult> VoicePreview([FromRoute] string tenantId, [FromBody] ReceptionistVoicePreviewRequest req)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
        var voice = string.IsNullOrWhiteSpace(req?.VoiceName) ? "Aoede" : req.VoiceName.Trim();
        var lang = string.IsNullOrWhiteSpace(req?.Language) ? "en-US" : req.Language.Trim();
        var text = string.IsNullOrWhiteSpace(req?.Text) ? GeminiLiveHelper.StandardGreeting(lang) : req.Text.Trim();
        var wav = await GeminiLiveHelper.SynthesizePreviewWavAsync(voice, lang, text);
        return File(wav, "audio/wav", "preview.wav");
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/calls")]
    public IActionResult ListCalls([FromRoute] string tenantId)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
        return Ok(ReceptionistStore.Instance.ListCalls(tenantId));
    }

    [HttpPut]
    [Route("/api/tenants/{tenantId}/calls/{callId}")]
    public IActionResult UpdateCallStatus([FromRoute] string tenantId, [FromRoute] string callId, [FromBody] ReceptionistUpdateCallStatusRequest req)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
        var ok = ReceptionistStore.Instance.UpdateCallStatus(tenantId, callId, req?.Status ?? "reviewed");
        return ok ? Ok(new { tenantId, callId, status = req?.Status }) : NotFound();
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/bookings")]
    public IActionResult ListBookings([FromRoute] string tenantId)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
        return Ok(ReceptionistStore.Instance.ListBookings(tenantId));
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/forwarding")]
    public IActionResult GetForwarding([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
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
    public IActionResult VerifyForwarding([FromRoute] string tenantId, [FromQuery] string since = null)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        var calls = ReceptionistStore.Instance.ListCalls(tenantId, 5);
        var verified = calls != null && calls.Count > 0;
        return Ok(new { tenantId, verified, since });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/calendar/google/url")]
    public IActionResult GetGoogleCalendarUrl([FromRoute] string tenantId)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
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
    public IActionResult GetUsage([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        var minutesLeft = Math.Max(0, tenant.MinutesLimit - tenant.MinutesUsed);
        var allowed = HasEntitlement(tenant);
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
    public async Task<IActionResult> SubscribeNative([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        try
        {
            if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
            await StripeAccountGuard.ValidateAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), ct);
            await using var gate = await PaymentOperationLock.AcquireAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), "receptionist:" + tenantId, ct);
            return await SubscribeNativeCore(tenantId, req, ct);
        }
        catch (Stripe.StripeException ex)
        {
            // Stripe errors (idempotency conflicts, declined params, API
            // outages) must surface as a handled 502, never an HTTP 500.
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                error = ex.StripeError?.Message ?? "Stripe request failed.",
                code = ex.StripeError?.Code
            });
        }
    }

    private async Task<IActionResult> SubscribeNativeCore([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();

        var requestedCountry = !string.IsNullOrWhiteSpace(req?.Country) ? req.Country : tenant.Country;
        var normalizedCountry = ReceptionistStore.NormalizeCountry(requestedCountry);
        if (!string.IsNullOrWhiteSpace(requestedCountry) && normalizedCountry == null)
            return BadRequest(new { error = "A valid ISO-3166 country code is required for localized AI Receptionist pricing." });

        var plan = ReceptionistStore.FindPlan(req?.Plan ?? "starter", normalizedCountry);
        if (plan == null || string.IsNullOrWhiteSpace(plan.StripePriceId))
            return BadRequest(new { error = "The selected monthly Stripe price is not configured for this country." });

        var publishableKey = GetStripePublishableKey();
        if (!(publishableKey.StartsWith("pk_live_") || publishableKey.StartsWith("pk_test_")))
            return StatusCode(503, new { error = "Stripe account key is not configured." });
        var client = CreateStripeClient();
        var customerId = tenant.StripeCustomerId;
        // Preserve the tenant's existing customer ID. The established Stripe
        // account configured for this mobile WebService remains the source of truth.
        // Validate that the configured Price exists in the dedicated ServiceApp S.L.
        // Stripe account and matches the published country price before creating
        // or modifying any subscription. This prevents cross-account Price IDs,
        // wrong currencies, inactive prices, and non-monthly products.
        Stripe.Price stripePrice;
        try
        {
            stripePrice = await new Stripe.PriceService(client).GetAsync(plan.StripePriceId, cancellationToken: ct);
        }
        catch (Stripe.StripeException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "The configured country price is not available in the ServiceApp S.L. Stripe account.",
                country = plan.Country,
                planId = plan.Id
            });
        }

        var stripeAmountMinor = stripePrice.UnitAmountDecimal.HasValue
            ? (long)decimal.Round(stripePrice.UnitAmountDecimal.Value, 0, MidpointRounding.AwayFromZero)
            : stripePrice.UnitAmount ?? -1L;
        if (!stripePrice.Active
            || stripePrice.Recurring == null || stripePrice.Recurring.IntervalCount != 1
            || !string.Equals(stripePrice.Recurring.Interval, "month", StringComparison.OrdinalIgnoreCase)
            || stripeAmountMinor != plan.AmountMinor
            || !string.Equals(stripePrice.Currency, plan.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new
            {
                error = "The configured Stripe Price does not match the active monthly country catalogue.",
                country = plan.Country,
                planId = plan.Id,
                expectedCurrency = plan.Currency,
                expectedAmountMinor = plan.AmountMinor
            });
        }
        // Tenant records can outlive Stripe customer records or contain an ID
        // created under a different Stripe account. Validate the reference against
        // the currently configured ServiceApp S.L. account before using it.
        if (!string.IsNullOrWhiteSpace(customerId))
        {
            try
            {
                var existingCustomer = await new Stripe.CustomerService(client).GetAsync(customerId, cancellationToken: ct);
                if (existingCustomer.Deleted == true || (existingCustomer.Metadata?.TryGetValue("tenant_id", out var owner) == true && owner != tenantId))
                    return Conflict(new { error = "The stored Stripe customer does not belong to this tenant." });
            }
            catch (Stripe.StripeException ex) when (
                string.Equals(ex.StripeError?.Code, "resource_missing", StringComparison.OrdinalIgnoreCase))
            {
                // Do not carry a customer/subscription reference that cannot exist
                // in this Stripe account into the subscription create/update calls.
                tenant.StripeCustomerId = null;
                tenant.StripeSubscriptionId = null;
                tenant.SubscriptionStatus = "inactive";
                tenant.PaymentFailed = false;
                tenant.PlanId = "free";
                tenant.MinutesLimit = 0;
                customerId = null;
                ReceptionistStore.Instance.SaveTenant(tenant);
            }
        }

        if (string.IsNullOrWhiteSpace(customerId))
        {
            var customerService = new Stripe.CustomerService(client);
            var customer = await customerService.CreateAsync(new Stripe.CustomerCreateOptions
            {
                Email = string.IsNullOrWhiteSpace(req?.Email) ? null : req.Email.Trim(),
                Name = $"ServiceApp Receptionist {tenantId}",
                Metadata = new Dictionary<string, string> { ["tenant_id"] = tenantId }
            }, new Stripe.RequestOptions
            {
                IdempotencyKey = $"receptionist-customer:{tenantId}"
            }, ct);
            customerId = customer.Id;
            tenant.StripeCustomerId = customerId;
            ReceptionistStore.Instance.SaveTenant(tenant);
        }

        var subscriptionService = new Stripe.SubscriptionService(client);
        Stripe.Subscription subscription = null;
        if (!string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId))
        {
            try
            {
                subscription = await subscriptionService.GetAsync(
                    tenant.StripeSubscriptionId,
                    new Stripe.SubscriptionGetOptions
                    {
                        Expand = new List<string> { "latest_invoice.payment_intent", "items.data.price" }
                    }, cancellationToken: ct);
            }
            catch (Stripe.StripeException ex) when (
                string.Equals(ex.StripeError?.Code, "resource_missing", StringComparison.OrdinalIgnoreCase))
            {
                // The stored subscription ID does not exist in this Stripe
                // account (legacy/cross-account record). Drop it so the
                // create below starts clean instead of reusing a dead ID in
                // every idempotency key and accumulating orphan subscriptions.
                subscription = null;
                tenant.StripeSubscriptionId = null;
                ReceptionistStore.Instance.SaveTenant(tenant);
            }
        }

        if (subscription != null && !SubscriptionBelongsToTenant(tenant, subscription))
            return Conflict(new { error = "The stored Stripe subscription does not belong to this tenant." });
        if (subscription?.Status == "trialing" || subscription?.Status == "paused")
            return Conflict(new { error = "The existing Stripe subscription requires reconciliation before a new payment." });
        var currentPriceId = subscription?.Items?.Data?.FirstOrDefault()?.Price?.Id;
        if (subscription != null && PaidSubscription(subscription, plan.StripePriceId, plan.Currency))
        {
            ApplySubscriptionState(tenantId, subscription);
            return Ok(new
            {
                tenantId,
                planId = plan.Id,
                customerId,
                ephemeralKeySecret = (string)null,
                paymentIntentClientSecret = (string)null,
                subscriptionId = subscription.Id,
                status = subscription.Status,
                publishableKey = GetStripePublishableKey(),
                amountMinor = plan.AmountMinor,
                currency = plan.Currency.ToUpperInvariant()
            });
        }

        if (subscription != null
            && (IsPaidSubscriptionStatus(subscription.Status)
                || string.Equals(subscription.Status, "past_due", StringComparison.OrdinalIgnoreCase))
            && !string.Equals(currentPriceId, plan.StripePriceId, StringComparison.Ordinal))
        {
            var existingItem = subscription.Items?.Data?.FirstOrDefault();
            if (existingItem == null)
                return Conflict(new { error = "The current subscription has no editable price item." });

            subscription = await subscriptionService.UpdateAsync(subscription.Id, new Stripe.SubscriptionUpdateOptions
            {
                Items = new List<Stripe.SubscriptionItemOptions>
                {
                    new() { Id = existingItem.Id, Price = plan.StripePriceId }
                },
                ProrationBehavior = "always_invoice",
                PaymentBehavior = "pending_if_incomplete",
                Metadata = new Dictionary<string, string>
                {
                    ["tenant_id"] = tenantId,
                    ["plan_id"] = plan.Id,
                    ["country"] = plan.Country ?? string.Empty
                },
                Expand = new List<string> { "latest_invoice.payment_intent", "items.data.price" }
            }, new Stripe.RequestOptions
            {
                IdempotencyKey = $"receptionist-plan-change:{tenantId}:{subscription.Id}:{plan.Id}:{plan.StripePriceId}"
            }, ct);
        }
        else if (subscription != null
            && (string.Equals(subscription.Status, "incomplete", StringComparison.OrdinalIgnoreCase)
                || string.Equals(subscription.Status, "active", StringComparison.OrdinalIgnoreCase)
                || string.Equals(subscription.Status, "past_due", StringComparison.OrdinalIgnoreCase))
            && string.Equals(currentPriceId, plan.StripePriceId, StringComparison.Ordinal))
        {
            // Reuse the same pending/overdue subscription on retries; never create a second charge.
        }
        else if (subscription != null
            && string.Equals(subscription.Status, "incomplete", StringComparison.OrdinalIgnoreCase))
        {
            // The customer selected a different plan while an earlier first invoice was unpaid.
            // Expire the old attempt before creating the replacement to avoid two payable invoices.
            await subscriptionService.CancelAsync(subscription.Id, new Stripe.SubscriptionCancelOptions
            {
                InvoiceNow = false,
                Prorate = false
            }, cancellationToken: ct);
            subscription = null;
        }
        else if (subscription != null)
        {
            // A cancelled, expired or unpaid subscription cannot be reused for a new purchase.
            subscription = null;
        }

        if (subscription == null)
        {
            var createOptions = new Stripe.SubscriptionCreateOptions
            {
                Customer = customerId,
                Items = new List<Stripe.SubscriptionItemOptions>
                {
                    new() { Price = plan.StripePriceId, Quantity = 1 }
                },
                PaymentBehavior = "default_incomplete",
                PaymentSettings = new Stripe.SubscriptionPaymentSettingsOptions
                {
                    SaveDefaultPaymentMethod = "on_subscription"
                },
                Metadata = new Dictionary<string, string>
                {
                    ["tenant_id"] = tenantId,
                    ["plan_id"] = plan.Id,
                    ["country"] = plan.Country ?? string.Empty
                },
                Expand = new List<string> { "latest_invoice.payment_intent", "items.data.price" }
            };
            subscription = await subscriptionService.CreateAsync(createOptions, new Stripe.RequestOptions
            {
                // The price ID is part of the key: tenants with a stale
                // StripeSubscriptionId retry creates with different country
                // prices, and reusing the old key made Stripe reject the
                // request as an idempotency-parameter conflict (HTTP 500).
                IdempotencyKey = $"receptionist-subscription:{tenantId}:{plan.Id}:{plan.StripePriceId}:{tenant.StripeSubscriptionId ?? "initial"}"
            }, ct);
        }

        tenant.StripeCustomerId = customerId;
        tenant.StripeSubscriptionId = subscription.Id;
        tenant.SubscriptionStatus = subscription.Status;
        tenant.Country = plan.Country ?? tenant.Country;
        tenant.Region = plan.Region ?? tenant.Region;
        ReceptionistStore.Instance.SaveTenant(tenant);
        ApplySubscriptionState(tenantId, subscription);
        var verifiedPaid = PaidSubscription(subscription, plan.StripePriceId, plan.Currency);

        var paymentIntentClientSecret = subscription.LatestInvoice?.PaymentIntent?.ClientSecret;
        if (!verifiedPaid && string.IsNullOrWhiteSpace(paymentIntentClientSecret))
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Stripe did not return the first subscription invoice payment secret. No payment has been confirmed." });

        var ephemeralKeySecret = string.Empty;
        try
        {
            var ephemeralKey = await new Stripe.EphemeralKeyService(client).CreateAsync(
                new Stripe.EphemeralKeyCreateOptions
                {
                    Customer = customerId,
                    StripeVersion = "2024-06-20"
                }, cancellationToken: ct);
            ephemeralKeySecret = ephemeralKey.Secret ?? string.Empty;
        }
        catch (Stripe.StripeException)
        {
            // PaymentSheet still works without saved-card access; do not fail a valid new payment.
        }

        return Ok(new
        {
            tenantId,
            planId = plan.Id,
            customerId,
            ephemeralKeySecret,
            paymentIntentClientSecret,
            subscriptionId = subscription.Id,
            status = verifiedPaid ? "active" : "incomplete",
            publishableKey = GetStripePublishableKey(),
            amountMinor = plan.AmountMinor,
            currency = plan.Currency.ToUpperInvariant()
        });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/checkout")]
    public IActionResult CreateCheckout([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
        return StatusCode(409, new { error = "Use the native Stripe subscription checkout." });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/pix")]
    public IActionResult CreatePix([FromRoute] string tenantId, [FromBody] ReceptionistPixRequest req)
    {
        if (!TenantAuthorized(ReceptionistStore.Instance.GetTenant(tenantId))) return Unauthorized();
        return StatusCode(409, new { error = "Use the native recurring Stripe subscription checkout." });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/verify")]
    public async Task<IActionResult> VerifyPayment([FromRoute] string tenantId, [FromBody] ReceptionistVerifyPaymentRequest req, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        if (req == null || string.IsNullOrWhiteSpace(req.Plan))
            return BadRequest(new { error = "Plan is required." });

        var plan = ReceptionistStore.FindPlan(req.Plan, req.Country ?? tenant.Country);
        if (plan == null) return BadRequest(new { error = "The selected plan is not configured." });

        await StripeAccountGuard.ValidateAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), "receptionist:" + tenantId, ct);
        tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (!TenantAuthorized(tenant)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(req.SubscriptionId) || req.SubscriptionId != tenant.StripeSubscriptionId)
            return BadRequest(new { error = "The tenant's Stripe subscription ID is required." });
        var subscription = await new Stripe.SubscriptionService(CreateStripeClient()).GetAsync(req.SubscriptionId,
            new Stripe.SubscriptionGetOptions { Expand = new List<string> { "items.data.price", "latest_invoice.payment_intent" } }, cancellationToken: ct);
        if (!SubscriptionBelongsToTenant(tenant, subscription)) return Forbid();
        if (subscription.Items?.Data?.FirstOrDefault()?.Price?.Id != plan.StripePriceId)
            return Conflict(new { tenantId, verified = false, status = "plan_mismatch" });
        var paid = PaidSubscription(subscription, plan.StripePriceId, plan.Currency);
        ApplySubscriptionState(tenantId, subscription);
        return Ok(new { tenantId, verified = paid, status = paid ? "active" : "payment_pending", plan = paid ? plan.Id : tenant.PlanId });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/cancel")]
    public async Task<IActionResult> CancelSubscription([FromRoute] string tenantId, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!TenantAuthorized(tenant)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId))
            return BadRequest(new { tenantId, cancelled = false, error = "No active Stripe subscription is linked to this tenant." });

        await StripeAccountGuard.ValidateAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), "receptionist:" + tenantId, ct);
        tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (!TenantAuthorized(tenant) || string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId)) return Unauthorized();
        var subscriptions = new Stripe.SubscriptionService(CreateStripeClient());
        var current = await subscriptions.GetAsync(tenant.StripeSubscriptionId, cancellationToken: ct);
        if (!SubscriptionBelongsToTenant(tenant, current)) return Forbid();
        var subscription = await subscriptions.UpdateAsync(
            tenant.StripeSubscriptionId,
            new Stripe.SubscriptionUpdateOptions { CancelAtPeriodEnd = true, Expand = new List<string> { "latest_invoice.payment_intent", "items.data.price" } },
            cancellationToken: ct);
        ApplySubscriptionState(tenantId, subscription);
        return Ok(new { tenantId, cancelled = subscription.CancelAtPeriodEnd, currentPeriodEndUtc = subscription.CurrentPeriodEnd });
    }

    [HttpPost]
    [Route("/api/billing/stripe-webhook")]
    [Route("/api/billing/webhook")]
    public async Task<IActionResult> StripeWebhook(CancellationToken ct)
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        // Verify only with the webhook signing secret for the same
        // ServiceApp S.L. Stripe account used by AI Receptionist billing.
        var webhookSecret = cfg["AppSettings:StripeWebhookSecret"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripeWebhookSecret")
            ?? Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET");
        if (string.IsNullOrWhiteSpace(webhookSecret))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Stripe webhook signing secret is not configured." });

        string payload;
        using (var reader = new StreamReader(Request.Body))
            payload = await reader.ReadToEndAsync(ct);

        JObject eventPayload;
        try
        {
            // The existing Stripe endpoint is pinned to a newer API version than
            // this Stripe.net package. Verify the signature, but read only stable
            // event IDs from the raw payload and retrieve the current Subscription
            // from Stripe using the server SDK's pinned API version.
            Stripe.EventUtility.ConstructEvent(
                payload, Request.Headers["Stripe-Signature"].ToString(), webhookSecret,
                throwOnApiVersionMismatch: false);
            eventPayload = JObject.Parse(payload);
        }
        catch (Exception)
        {
            return BadRequest(new { error = "Invalid Stripe webhook signature or payload." });
        }

        var eventType = (string)eventPayload["type"];
        var eventObject = eventPayload["data"]?["object"];
        string subscriptionId = null;
        if (eventType != null && eventType.StartsWith("customer.subscription.", StringComparison.OrdinalIgnoreCase))
        {
            subscriptionId = (string)eventObject?["id"];
        }
        else if (eventType == "invoice.paid" || eventType == "invoice.payment_failed")
        {
            var subscriptionToken = eventObject?["parent"]?["subscription_details"]?["subscription"];
            if (subscriptionToken?.Type == JTokenType.Object)
                subscriptionId = (string)subscriptionToken["id"];
            else
                subscriptionId = (string)subscriptionToken ?? (string)eventObject?["subscription"];
        }

        if (!string.IsNullOrWhiteSpace(subscriptionId))
        {
            await StripeAccountGuard.ValidateAsync(cfg, ct);
            var latest = await new Stripe.SubscriptionService(CreateStripeClient()).GetAsync(
                subscriptionId,
                new Stripe.SubscriptionGetOptions
                {
                    Expand = new List<string> { "items.data.price", "latest_invoice.payment_intent" }
                }, cancellationToken: ct);
            var tenantId = latest.Metadata != null && latest.Metadata.TryGetValue("tenant_id", out var owner)
                ? owner : ReceptionistStore.Instance.FindTenantByStripeSubscriptionId(subscriptionId)?.TenantId;
            if (!string.IsNullOrWhiteSpace(tenantId))
            {
                await using var gate = await PaymentOperationLock.AcquireAsync(cfg, "receptionist:" + tenantId, ct);
                // Re-read after acquiring the lock: stale events cannot replace a
                // newer subscription or undo a later payment.
                latest = await new Stripe.SubscriptionService(CreateStripeClient()).GetAsync(subscriptionId,
                    new Stripe.SubscriptionGetOptions { Expand = new List<string> { "items.data.price", "latest_invoice.payment_intent" } }, cancellationToken: ct);
                ApplySubscriptionState(tenantId, latest);
            }
        }

        return Ok(new { received = true });
    }

    [HttpPost]
    [Route("/api/twilio/voice")]
    [Route("/api/twilio/voice/{tenantId}")]
    public IActionResult TwilioVoiceWebhook([FromRoute] string tenantId = null)
    {
        var secret = ReceptionistMediaAccess.AuthToken();
        if (string.IsNullOrWhiteSpace(secret) || !Request.HasFormContentType) return Unauthorized();
        var form = Request.Form.ToDictionary(x => x.Key, x => x.Value.ToString());
        if (!new Twilio.Security.RequestValidator(secret).Validate(Request.GetDisplayUrl(), form, Request.Headers["X-Twilio-Signature"].ToString())) return Unauthorized();
        // Never guess a tenant from the last updated user or a shared number.
        var tenant = string.IsNullOrWhiteSpace(tenantId) ? null : ReceptionistStore.Instance.GetTenant(tenantId);
        if (!HasEntitlement(tenant)) return Content("<Response><Hangup/></Response>", "application/xml");
        var callSid = form.GetValueOrDefault("CallSid");
        if (string.IsNullOrWhiteSpace(callSid)) return BadRequest();
        var token = ReceptionistMediaAccess.Issue(tenantId, callSid, secret);
        var escape = (string value) => System.Security.SecurityElement.Escape(value ?? string.Empty);
        var wsUrl = "wss://api.serviceapp.mobi/Areas/api/Receptionist/TwilioMediaStreamHandler.ashx";
        var twiml = $"<Response><Connect><Stream url=\"{wsUrl}\"><Parameter name=\"tenantId\" value=\"{escape(tenantId)}\"/><Parameter name=\"streamToken\" value=\"{escape(token)}\"/><Parameter name=\"callerPhone\" value=\"{escape(form.GetValueOrDefault("From"))}\"/></Stream></Connect></Response>";
        return Content(twiml, "application/xml");
    }

    [HttpPost]
    [Route("/api/twilio/status")]
    public IActionResult TwilioStatusWebhook()
    {
        return Ok(new { received = true });
    }
}

