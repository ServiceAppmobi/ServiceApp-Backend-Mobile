using System.Security.Cryptography;
using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using RoyalApps.Areas.api.Receptionist;
using Twilio.Security;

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
        return cfg["AppSettings:StripePublishableKey"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripePublishableKey")
            ?? Environment.GetEnvironmentVariable("STRIPE_PUBLISHABLE_KEY")
            ?? string.Empty;
    }

    private static bool IsPaidSubscriptionStatus(string status) =>
        string.Equals(status, "active", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "trialing", StringComparison.OrdinalIgnoreCase);

    private static void ApplySubscriptionState(string tenantId, Stripe.Subscription subscription)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || subscription == null) return;
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return;

        var priceId = subscription.Items?.Data?.FirstOrDefault()?.Price?.Id;
        var plan = ReceptionistStore.FindPlanByPriceId(priceId);
        tenant.StripeCustomerId = subscription.CustomerId ?? tenant.StripeCustomerId;
        tenant.StripeSubscriptionId = subscription.Id;
        tenant.StripePriceId = priceId ?? tenant.StripePriceId;
        tenant.SubscriptionStatus = subscription.Status;
        tenant.CurrentPeriodEndUtc = subscription.CurrentPeriodEnd == default
            ? tenant.CurrentPeriodEndUtc : subscription.CurrentPeriodEnd;
        tenant.PaidUntilUtc = tenant.CurrentPeriodEndUtc;
        tenant.CancelAtPeriodEnd = subscription.CancelAtPeriodEnd;

        if (IsPaidSubscriptionStatus(subscription.Status))
        {
            if (plan != null)
            {
                tenant.PlanId = plan.Id;
                tenant.MinutesLimit = plan.Minutes;
            }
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
        var number = ReceptionistStore.DefaultTwilioNumber();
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
                    Status = string.IsNullOrWhiteSpace(number) ? "unavailable" : "active"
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

        var country = ReceptionistStore.NormalizeCountry(req.Country);
        if (!string.IsNullOrWhiteSpace(req.Country) && country == null)
            return BadRequest(new { error = "A valid ISO-3166 alpha-2 or alpha-3 country code is required." });

        var existing = ReceptionistStore.Instance.GetTenantByOwner(ownerId);
        if (existing != null)
        {
            existing.Country = country ?? existing.Country;
            existing.Config ??= ReceptionistConfigDto.CreateDefault();
            if (!string.IsNullOrWhiteSpace(req.Language))
                existing.Config.VoiceLanguage = ReceptionistStore.DefaultVoiceLocale(country ?? existing.Country, req.Language);
            else if (string.IsNullOrWhiteSpace(existing.Config.VoiceLanguage))
                existing.Config.VoiceLanguage = ReceptionistStore.DefaultVoiceLocale(country ?? existing.Country);
            var existingLanguages = ReceptionistStore.LanguagesForRegion(ReceptionistStore.RegionForCountry(country ?? existing.Country));
            var selectedLanguage = (existing.Config.VoiceLanguage ?? "en-US").Split('-')[0].ToLowerInvariant();
            if (!existingLanguages.Contains(selectedLanguage)) existingLanguages.Insert(0, selectedLanguage);
            existing.Config.AcceptedLanguages = string.Join(",", existingLanguages.Distinct(StringComparer.OrdinalIgnoreCase));
            ReceptionistStore.Instance.SaveTenant(existing);
            return Ok(ToTenantInfo(existing));
        }

        var cfg = ReceptionistConfigDto.CreateDefault();
        if (!string.IsNullOrWhiteSpace(req.BusinessName)) cfg.BusinessName = req.BusinessName.Trim();
        if (!string.IsNullOrWhiteSpace(req.OwnerName)) cfg.OwnerName = req.OwnerName.Trim();
        if (!string.IsNullOrWhiteSpace(req.Phone)) cfg.TransferNumber = req.Phone.Trim();
        cfg.VoiceLanguage = ReceptionistStore.DefaultVoiceLocale(country, req.Language);
        var availableLanguages = ReceptionistStore.LanguagesForRegion(ReceptionistStore.RegionForCountry(country));
        var registeredLanguage = cfg.VoiceLanguage.Split('-')[0].ToLowerInvariant();
        if (!availableLanguages.Contains(registeredLanguage)) availableLanguages.Insert(0, registeredLanguage);
        cfg.AcceptedLanguages = string.Join(",", availableLanguages.Distinct(StringComparer.OrdinalIgnoreCase));

        var tenant = new ReceptionistTenantRecord
        {
            TenantId = Guid.NewGuid().ToString("N"),
            OwnerUserId = ownerId,
            ApiKey = GenerateApiKey(),
            TwilioNumber = ReceptionistStore.DefaultTwilioNumber(), // Shared AI Agent number; businesses keep and forward from their original phone line.
            PlanId = "free",
            MinutesUsed = 0,
            MinutesLimit = 0,
            Country = country,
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
        return Ok(ToTenantInfo(tenant));
    }

    [HttpPut]
    [Route("/api/tenants/{tenantId}/config")]
    public IActionResult SaveConfig([FromRoute] string tenantId, [FromBody] ReceptionistConfigDto config)
    {
        if (config == null) return BadRequest(new { error = "Config is required." });
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (!string.IsNullOrWhiteSpace(config.BusinessPhoneNumber))
        {
            var businessDigits = ReceptionistStore.NormalizeDigits(config.BusinessPhoneNumber);
            if (businessDigits.Length < 6 || businessDigits.Length > 15)
                return BadRequest(new { error = "The existing business phone must be supplied in international format with 6 to 15 digits." });
            config.BusinessPhoneNumber = "+" + businessDigits;
        }
        var previouslyConsented = tenant.Config?.WhatsappConsentGiven ?? false;
        if (!config.WhatsappConsentGiven)
        {
            // Turning consent off immediately disables WhatsApp summaries.
            config.WhatsappSummaries = false;
            config.WhatsappConsentAtUtc = null;
        }
        else if (!previouslyConsented || tenant.Config?.WhatsappConsentAtUtc == null)
        {
            // Record the server-side time of the explicit opt-in.
            config.WhatsappConsentAtUtc = DateTime.UtcNow;
        }

        // A delivery preference can never substitute for explicit WhatsApp consent.
        if (!config.WhatsappConsentGiven) config.WhatsappSummaries = false;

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
        return Ok(ReceptionistStore.CuratedVoices);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/live-token")]
    public async Task<IActionResult> CreateLiveToken([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        var token = await GeminiLiveHelper.CreateEphemeralTokenAsync(tenant.Config ?? ReceptionistConfigDto.CreateDefault());
        return Ok(token);
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/voice-preview")]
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
    public IActionResult ListCalls([FromRoute] string tenantId)
    {
        return Ok(ReceptionistStore.Instance.ListCalls(tenantId));
    }

    [HttpPut]
    [Route("/api/tenants/{tenantId}/calls/{callId}")]
    public IActionResult UpdateCallStatus([FromRoute] string tenantId, [FromRoute] string callId, [FromBody] ReceptionistUpdateCallStatusRequest req)
    {
        var ok = ReceptionistStore.Instance.UpdateCallStatus(tenantId, callId, req?.Status ?? "reviewed");
        return ok ? Ok(new { tenantId, callId, status = req?.Status }) : NotFound();
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/bookings")]
    public IActionResult ListBookings([FromRoute] string tenantId)
    {
        return Ok(ReceptionistStore.Instance.ListBookings(tenantId));
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/forwarding")]
    public IActionResult GetForwarding([FromRoute] string tenantId)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        var number = ReceptionistStore.DefaultTwilioNumber();
        if (string.IsNullOrWhiteSpace(number)) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The shared AI Agent forwarding number is not configured." });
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
        var calls = ReceptionistStore.Instance.ListCalls(tenantId, 5);
        var verified = calls != null && calls.Count > 0;
        return Ok(new { tenantId, verified, since });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/calendar/google/url")]
    public IActionResult GetGoogleCalendarUrl([FromRoute] string tenantId)
    {
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { tenantId, connected = false, error = "Google Calendar OAuth is not configured or completed. Appointment requests must not be treated as confirmed." });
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
    public async Task<IActionResult> SubscribeNative([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });

        var requestedCountry = !string.IsNullOrWhiteSpace(req?.Country) ? req.Country : tenant.Country;
        var normalizedCountry = ReceptionistStore.NormalizeCountry(requestedCountry);
        if (!string.IsNullOrWhiteSpace(requestedCountry) && normalizedCountry == null)
            return BadRequest(new { error = "A valid ISO-3166 country code is required for localized AI Receptionist pricing." });

        var plan = ReceptionistStore.FindPlan(req?.Plan ?? "starter", normalizedCountry);
        if (plan == null || string.IsNullOrWhiteSpace(plan.StripePriceId))
            return BadRequest(new { error = "The selected monthly Stripe price is not configured for this country." });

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
            || stripePrice.Recurring == null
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
            catch (Stripe.StripeException)
            {
                // A stale local Stripe ID must not prevent a new valid subscription.
                subscription = null;
            }
        }

        var currentPriceId = subscription?.Items?.Data?.FirstOrDefault()?.Price?.Id;
        if (subscription != null && IsPaidSubscriptionStatus(subscription.Status)
            && string.Equals(currentPriceId, plan.StripePriceId, StringComparison.Ordinal))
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
                IdempotencyKey = $"receptionist-plan-change:{tenantId}:{subscription.Id}:{plan.Id}"
            }, ct);
        }
        else if (subscription != null
            && (string.Equals(subscription.Status, "incomplete", StringComparison.OrdinalIgnoreCase)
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
                IdempotencyKey = $"receptionist-subscription:{tenantId}:{plan.Id}:{tenant.StripeSubscriptionId ?? "initial"}"
            }, ct);
        }

        tenant.StripeCustomerId = customerId;
        tenant.StripeSubscriptionId = subscription.Id;
        tenant.SubscriptionStatus = subscription.Status;
        tenant.Country = plan.Country ?? tenant.Country;
        tenant.Region = plan.Region ?? tenant.Region;
        if (IsPaidSubscriptionStatus(subscription.Status))
            ApplySubscriptionState(tenantId, subscription);
        else
            ReceptionistStore.Instance.SaveTenant(tenant);

        var paymentIntentClientSecret = subscription.LatestInvoice?.PaymentIntent?.ClientSecret;
        if (!IsPaidSubscriptionStatus(subscription.Status) && string.IsNullOrWhiteSpace(paymentIntentClientSecret))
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
            status = string.IsNullOrWhiteSpace(paymentIntentClientSecret) ? subscription.Status : "incomplete",
            publishableKey = GetStripePublishableKey(),
            amountMinor = plan.AmountMinor,
            currency = plan.Currency.ToUpperInvariant()
        });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/checkout")]
    public async Task<IActionResult> CreateCheckout([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (req == null) return BadRequest(new { error = "Checkout details are required." });

        var requestedCountry = !string.IsNullOrWhiteSpace(req.Country) ? req.Country : tenant.Country;
        var normalizedCountry = ReceptionistStore.NormalizeCountry(requestedCountry);
        if (!string.IsNullOrWhiteSpace(requestedCountry) && normalizedCountry == null)
            return BadRequest(new { error = "A valid ISO-3166 country code is required for localized AI Receptionist pricing." });

        var tenantCountry = ReceptionistStore.NormalizeCountry(tenant.Country);
        if (tenantCountry != null && normalizedCountry != null
            && !string.Equals(tenantCountry, normalizedCountry, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "The checkout country must match the registered tenant country." });

        var plan = ReceptionistStore.FindPlan(req.Plan ?? "starter", normalizedCountry);
        if (plan == null || string.IsNullOrWhiteSpace(plan.StripePriceId))
            return BadRequest(new { error = "The selected monthly Stripe price is not configured for this country." });

        var client = CreateStripeClient();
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
                country = normalizedCountry,
                planId = plan.Id
            });
        }

        if (!stripePrice.Active
            || stripePrice.Recurring == null
            || !string.Equals(stripePrice.Recurring.Interval, "month", StringComparison.OrdinalIgnoreCase)
            || stripePrice.UnitAmount != plan.AmountMinor
            || !string.Equals(stripePrice.Currency, plan.Currency, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { error = "The configured Stripe Price does not match the active monthly country catalogue.", country = normalizedCountry, planId = plan.Id });

        Stripe.Product stripeProduct;
        try
        {
            stripeProduct = await new Stripe.ProductService(client).GetAsync(stripePrice.ProductId, cancellationToken: ct);
        }
        catch (Stripe.StripeException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The configured Stripe product is not available in the ServiceApp S.L. account.", country = normalizedCountry, planId = plan.Id });
        }
        if (!stripeProduct.Active)
            return Conflict(new { error = "The configured Stripe product is inactive and cannot be used for new subscriptions.", country = normalizedCountry, planId = plan.Id });

        var sessionService = new Stripe.Checkout.SessionService(client);
        var session = await sessionService.CreateAsync(new Stripe.Checkout.SessionCreateOptions
        {
            Mode = "subscription",
            CustomerEmail = string.IsNullOrWhiteSpace(req.Email) ? null : req.Email.Trim(),
            SuccessUrl = "https://api.serviceapp.mobi/health?checkout=success",
            CancelUrl = "https://api.serviceapp.mobi/health?checkout=cancel",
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
                ["plan_id"] = plan.Id,
                ["country"] = normalizedCountry ?? string.Empty
            },
            SubscriptionData = new Stripe.Checkout.SessionSubscriptionDataOptions
            {
                Metadata = new Dictionary<string, string>
                {
                    ["tenant_id"] = tenantId,
                    ["plan_id"] = plan.Id,
                    ["country"] = normalizedCountry ?? string.Empty
                }
            }
        }, cancellationToken: ct);

        return Ok(new { tenantId, planId = plan.Id, sessionId = session.Id, url = session.Url });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/pix")]
    public IActionResult CreatePix([FromRoute] string tenantId, [FromBody] ReceptionistPixRequest req)
    {
        return Ok(new { tenantId, plan = req?.Plan });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/verify")]
    public async Task<IActionResult> VerifyPayment([FromRoute] string tenantId, [FromBody] ReceptionistVerifyPaymentRequest req, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (req == null || string.IsNullOrWhiteSpace(req.Plan))
            return BadRequest(new { error = "Plan is required." });

        var plan = ReceptionistStore.FindPlan(req.Plan, req.Country ?? tenant.Country);
        if (plan == null) return BadRequest(new { error = "The selected plan is not configured." });

        var client = CreateStripeClient();
        if (!string.IsNullOrWhiteSpace(req.SubscriptionId))
        {
            var subscription = await new Stripe.SubscriptionService(client).GetAsync(
                req.SubscriptionId,
                new Stripe.SubscriptionGetOptions
                {
                    Expand = new List<string> { "items.data.price" }
                }, cancellationToken: ct);

            var metadataTenantId = subscription.Metadata != null && subscription.Metadata.TryGetValue("tenant_id", out var owner)
                ? owner : null;
            if (!string.Equals(metadataTenantId, tenantId, StringComparison.Ordinal)
                && !string.Equals(tenant.StripeSubscriptionId, subscription.Id, StringComparison.Ordinal))
                return Forbid();

            if (IsPaidSubscriptionStatus(subscription.Status))
            {
                var actualPriceId = subscription.Items?.Data?.FirstOrDefault()?.Price?.Id;
                if (!string.Equals(actualPriceId, plan.StripePriceId, StringComparison.Ordinal))
                    return Conflict(new { tenantId, verified = false, status = "plan_mismatch" });
                ApplySubscriptionState(tenantId, subscription);
                return Ok(new { tenantId, verified = true, status = subscription.Status, plan = plan.Id });
            }

            ApplySubscriptionState(tenantId, subscription);
            return Ok(new { tenantId, verified = false, status = subscription.Status, plan = tenant.PlanId });
        }

        if (!string.IsNullOrWhiteSpace(req.PaymentIntentId))
        {
            var intent = await new Stripe.PaymentIntentService(client).GetAsync(req.PaymentIntentId, cancellationToken: ct);
            var intentTenantId = intent.Metadata != null && intent.Metadata.TryGetValue("tenant_id", out var owner)
                ? owner : null;
            var intentPlanId = intent.Metadata != null && intent.Metadata.TryGetValue("plan_id", out var planId)
                ? planId : null;
            if (!string.Equals(intentTenantId, tenantId, StringComparison.Ordinal)
                || !string.Equals(intentPlanId, plan.Id, StringComparison.Ordinal))
                return Forbid();
            if (!string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
                return Ok(new { tenantId, verified = false, status = intent.Status, plan = tenant.PlanId });
            if (intent.Amount != plan.AmountMinor
                || !string.Equals(intent.Currency, plan.Currency, StringComparison.OrdinalIgnoreCase))
                return Conflict(new { tenantId, verified = false, status = "amount_or_currency_mismatch" });

            tenant.PlanId = plan.Id;
            tenant.MinutesLimit = plan.Minutes;
            tenant.SubscriptionStatus = "active";
            tenant.PaymentFailed = false;
            tenant.PaidUntilUtc = DateTime.UtcNow.AddMonths(1);
            tenant.Country = plan.Country ?? tenant.Country;
            tenant.Region = plan.Region ?? tenant.Region;
            ReceptionistStore.Instance.SaveTenant(tenant);
            return Ok(new { tenantId, verified = true, status = "active", plan = plan.Id });
        }

        return BadRequest(new { error = "A Stripe subscription ID or payment intent ID is required." });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/cancel")]
    public async Task<IActionResult> CancelSubscription([FromRoute] string tenantId, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "Tenant not found." });
        if (string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId))
            return BadRequest(new { tenantId, cancelled = false, error = "No active Stripe subscription is linked to this tenant." });

        var subscription = await new Stripe.SubscriptionService(CreateStripeClient()).UpdateAsync(
            tenant.StripeSubscriptionId,
            new Stripe.SubscriptionUpdateOptions { CancelAtPeriodEnd = true },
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
            var latest = await new Stripe.SubscriptionService(CreateStripeClient()).GetAsync(
                subscriptionId,
                new Stripe.SubscriptionGetOptions
                {
                    Expand = new List<string> { "items.data.price" }
                }, cancellationToken: ct);
            var tenantId = latest.Metadata != null && latest.Metadata.TryGetValue("tenant_id", out var owner)
                ? owner : ReceptionistStore.Instance.FindTenantByStripeSubscriptionId(subscriptionId)?.TenantId;
            if (!string.IsNullOrWhiteSpace(tenantId))
                ApplySubscriptionState(tenantId, latest);
        }

        return Ok(new { received = true });
    }

    private bool IsValidTwilioWebhook()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var token = cfg["Integrations:Twilio:AuthToken"] ?? Environment.GetEnvironmentVariable("Integrations__Twilio__AuthToken") ?? Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN") ?? cfg["TwilioAuthToken"];
        var signature = Request.Headers["X-Twilio-Signature"].ToString();
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(signature) || !Request.HasFormContentType) return false;
        var url = Request.Scheme + "://" + Request.Host + Request.Path + Request.QueryString;
        var parameters = Request.Form.ToDictionary(x => x.Key, x => x.Value.ToString());
        return new RequestValidator(token).Validate(url, parameters, signature);
    }

    [HttpPost]
    [Route("/api/twilio/voice")]
    [Route("/api/twilio/voice/{tenantId}")]
    public IActionResult TwilioVoiceWebhook([FromRoute] string tenantId = null)
    {
        if (!IsValidTwilioWebhook()) return StatusCode(StatusCodes.Status403Forbidden, new { error = "Invalid Twilio webhook signature or missing Twilio credentials." });
        var callerPhone = Request.Form["From"].ToString();
        var toPhone = Request.Form["To"].ToString();
        var expectedAiNumber = ReceptionistStore.DefaultTwilioNumber();
        if (string.IsNullOrWhiteSpace(expectedAiNumber)
            || ReceptionistStore.NormalizeDigits(toPhone) != ReceptionistStore.NormalizeDigits(expectedAiNumber))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "The call was not forwarded to the configured shared AI Agent number." });
        // ForwardedFrom is the business phone originally dialled by the customer.
        // From remains the caller's original number; To is the shared AI Agent number.
        var forwardedBusinessPhone = Request.Form["ForwardedFrom"].ToString();
        if (string.IsNullOrWhiteSpace(callerPhone) || string.IsNullOrWhiteSpace(forwardedBusinessPhone))
            return StatusCode(StatusCodes.Status400BadRequest, new { error = "Twilio must provide both the original caller number and ForwardedFrom business number." });
        var matchedTenant = ReceptionistStore.Instance.FindTenantByBusinessPhoneNumber(forwardedBusinessPhone);
        if (matchedTenant == null) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The forwarded business number is not registered uniquely to an AI Receptionist tenant." });
        if (!string.IsNullOrWhiteSpace(tenantId) && !string.Equals(tenantId, matchedTenant.TenantId, StringComparison.Ordinal)) return StatusCode(StatusCodes.Status403Forbidden, new { error = "The route tenant does not match the originally dialled business number." });
        tenantId = matchedTenant.TenantId;
        var wsUrl = "wss://" + Request.Host.Value + "/Areas/api/Receptionist/TwilioMediaStreamHandler.ashx";
        var safeTenant = System.Security.SecurityElement.Escape(tenantId);
        var safeCaller = System.Security.SecurityElement.Escape(callerPhone ?? string.Empty);
        var parameters = "<Parameter name=\"tenantId\" value=\"" + safeTenant + "\" /><Parameter name=\"callerPhone\" value=\"" + safeCaller + "\" />";
        var twiml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response><Connect><Stream url=\"" + wsUrl + "\">" + parameters + "</Stream></Connect></Response>";
        return Content(twiml, "application/xml");
    }
    [HttpPost]
    [Route("/api/twilio/status")]
    public IActionResult TwilioStatusWebhook()
    {
        if (!IsValidTwilioWebhook())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Invalid Twilio status callback signature or missing Twilio credentials." });
        var messageSid = Request.Form["MessageSid"].ToString();
        var messageStatus = Request.Form["MessageStatus"].ToString();
        if (string.IsNullOrWhiteSpace(messageStatus))
            messageStatus = Request.Form["SmsStatus"].ToString();
        if (string.IsNullOrWhiteSpace(messageSid) || ReceptionistStore.NormalizeTwilioMessageStatus(messageStatus) == null)
            return BadRequest(new { error = "A valid Twilio MessageSid and MessageStatus are required." });

        var updated = ReceptionistStore.Instance.UpdateOutboundMessageStatus(
            messageSid,
            messageStatus,
            Request.Form["ErrorCode"].ToString(),
            Request.Form["To"].ToString(),
            Request.Form["From"].ToString());
        return Ok(new { received = true, updated });
    }
}
