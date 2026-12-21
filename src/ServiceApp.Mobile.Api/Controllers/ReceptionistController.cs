using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using Stripe;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Receptionist;
using RoyalApps.Areas.API.Filters;

namespace RoyalApps.Areas.API;

[AllowAnonymous]
public class ReceptionistController : ApiControllerBase
{
    private static bool HasPaidSubscription(ReceptionistTenantRecord tenant)
        => tenant != null && tenant.HasActiveEntitlement(DateTime.UtcNow);

    private static bool HasActivePaidPlanOrRecurringSubscription(ReceptionistTenantRecord tenant)
    {
        if (tenant == null || !tenant.HasActiveEntitlement(DateTime.UtcNow)) return false;
        if (tenant.HasNativeOneOffPlan) return true;
        if (string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId)
            || !tenant.StripeSubscriptionId.StartsWith("sub_", StringComparison.Ordinal))
            return false;
        var status = (tenant.SubscriptionStatus ?? string.Empty).ToLowerInvariant();
        return status == "active" || status == "trialing" || status == "past_due";
    }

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

    private async Task<Stripe.Customer> GetOrCreateTenantStripeCustomerAsync(
        ReceptionistTenantRecord tenant, string email, CancellationToken ct)
    {
        if (tenant == null) throw new ArgumentNullException(nameof(tenant));
        var customers = new Stripe.CustomerService(CreateStripeClient());
        if (!string.IsNullOrWhiteSpace(tenant.StripeCustomerId))
        {
            try
            {
                var existing = await customers.GetAsync(tenant.StripeCustomerId, cancellationToken: ct);
                if (existing?.Metadata != null
                    && existing.Metadata.TryGetValue("tenant_id", out var linkedTenant)
                    && !string.Equals(linkedTenant, tenant.TenantId, StringComparison.Ordinal))
                    throw new InvalidOperationException("Stripe customer belongs to a different tenant.");
                return existing;
            }
            catch (StripeException ex) when (ex.StripeError?.Code == "resource_missing")
            {
                tenant.StripeCustomerId = null;
            }
        }

        var customer = await customers.CreateAsync(new Stripe.CustomerCreateOptions
        {
            Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
            Name = "ServiceApp AI Receptionist " + tenant.TenantId,
            Metadata = new Dictionary<string, string> { ["tenant_id"] = tenant.TenantId }
        }, cancellationToken: ct);
        tenant.StripeCustomerId = customer.Id;
        ReceptionistStore.Instance.SaveTenant(tenant);
        return customer;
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

    private static ReceptionistTenantInfoDto ToTenantInfo(ReceptionistTenantRecord t, bool includeApiKey = false)
    {
        var number = string.IsNullOrWhiteSpace(t.TwilioNumber) ? ReceptionistStore.DefaultTwilioNumber() : t.TwilioNumber;
        return new ReceptionistTenantInfoDto
        {
            Id = t.TenantId,
            ApiKey = includeApiKey ? t.ApiKey : null,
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

        // A body UserId is not proof of ownership. For signed-in users,
        // resolve existing owner formats only from validated token claims
        // and server-side account linkage. Anonymous first-time provision
        // remains possible only with the shared application Api-Key.
        var authenticated = User?.Identity?.IsAuthenticated == true;
        var authenticatedIds = authenticated
            ? User.Claims
                .Where(c => c.Type == System.Security.Claims.ClaimTypes.NameIdentifier
                    || c.Type == System.Security.Claims.ClaimTypes.Name
                    || c.Type == System.Security.Claims.ClaimTypes.Email
                    || c.Type == "sub" || c.Type == "name" || c.Type == "email")
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList()
            : new List<string>();

        if (authenticated && !string.IsNullOrWhiteSpace(User.Identity?.Name)
            && !authenticatedIds.Contains(User.Identity.Name, StringComparer.OrdinalIgnoreCase))
            authenticatedIds.Insert(0, User.Identity.Name);

        var bodyOwnerId = string.IsNullOrWhiteSpace(req.UserId) ? null : req.UserId.Trim();
        var linkage = authenticated
            ? ReceptionistStore.Instance.GetAccountLinkage(authenticatedIds)
            : null;
        var trustedOwnerIds = linkage?.OwnerIds ?? authenticatedIds;

        ReceptionistTenantRecord existing = null;
        foreach (var ownerId in trustedOwnerIds)
        {
            existing = ReceptionistStore.Instance.GetTenantByOwner(ownerId);
            if (existing != null) break;
        }

        // If a tenant already belongs to this authenticated identity, return
        // it. Never let a caller choose another account by supplying UserId.
        if (existing != null)
            return Ok(ToTenantInfo(existing, true));

        var bodyTenant = bodyOwnerId == null
            ? null
            : ReceptionistStore.Instance.GetTenantByOwner(bodyOwnerId);

        var providedTenantKey = Request.Headers["x-api-key"].FirstOrDefault();
        if (bodyTenant != null)
        {
            // Possession of the tenant-specific secret is valid recovery
            // proof. The shared app Api-Key alone is deliberately not.
            if (FixedTimeEquals(providedTenantKey, bodyTenant.ApiKey))
            {
                if (authenticated && trustedOwnerIds.Count > 0)
                {
                    bodyTenant.OwnerUserId = trustedOwnerIds[0];
                    ReceptionistStore.Instance.SaveTenant(bodyTenant);
                }
                return Ok(ToTenantInfo(bodyTenant, true));
            }

            // Do not disclose whether the body-supplied owner has a tenant,
            // nor return its private ApiKey, without tenant key or login.
            if (!authenticated)
                return Unauthorized(new
                {
                    error = "tenant_recovery_requires_login",
                    message = "Please sign in again to recover your Receptionist account.",
                    action = "sign_in"
                });
            // A signed-in caller who cannot prove the body tenant belongs
            // to them gets a new tenant under their authenticated identity;
            // the unrelated tenant remains untouched.
        }

        if (!authenticated)
        {
            var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            var expectedAppKey = cfg["AppSettings:Api-Key"] ?? cfg["Api-Key"];
            var providedAppKey = Request.Headers["Api-Key"].FirstOrDefault();
            if (!FixedTimeEquals(providedAppKey, expectedAppKey) || string.IsNullOrWhiteSpace(bodyOwnerId))
                return Unauthorized(new
                {
                    error = "unauthorized",
                    message = "Please sign in to set up your Receptionist account.",
                    action = "sign_in"
                });
        }

        var owner = authenticated
            ? (User.Identity?.Name ?? authenticatedIds.FirstOrDefault())
            : bodyOwnerId;
        if (string.IsNullOrWhiteSpace(owner))
            return Unauthorized(new { error = "unauthorized", action = "sign_in" });

        var tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner(
            owner,
            req.BusinessName,
            req.OwnerName,
            req.Phone,
            req.Language);
        return Ok(ToTenantInfo(tenant, true));
    }

    private static bool FixedTimeEquals(string provided, string expected)
    {
        if (string.IsNullOrWhiteSpace(provided) || string.IsNullOrWhiteSpace(expected))
            return false;
        var a = System.Text.Encoding.UTF8.GetBytes(provided.Trim());
        var b = System.Text.Encoding.UTF8.GetBytes(expected.Trim());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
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
        var allowed = tenant.HasActiveEntitlement(DateTime.UtcNow);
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
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "tenant_not_found" });
        if (HasActivePaidPlanOrRecurringSubscription(tenant))
            return Conflict(new { error = "recurring_subscription_already_active" });
        var plan = ReceptionistStore.FindPlan(req?.Plan ?? "starter", req?.Country);
        if (plan == null) return BadRequest(new { error = "plan_not_available_for_country" });

        var country = req?.Country ?? plan.Country ?? tenant.Country ?? "BR";
        var customer = await GetOrCreateTenantStripeCustomerAsync(tenant, req?.Email, ct);
        tenant.Country = ReceptionistStore.NormalizeCountry(country) ?? tenant.Country;
        tenant.StripePriceId = plan.StripePriceId;
        ReceptionistStore.Instance.SaveTenant(tenant);

        var intentService = new Stripe.PaymentIntentService(CreateStripeClient());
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
                ["plan_id"] = plan.Id,
                ["country"] = country,
                ["price_id"] = plan.StripePriceId
            }
        }, cancellationToken: ct);

        var ephemeralKeySecret = string.Empty;
        try
        {
            var ephService = new Stripe.EphemeralKeyService(CreateStripeClient());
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
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "tenant_not_found" });
        if (HasActivePaidPlanOrRecurringSubscription(tenant))
            return Conflict(new { error = "recurring_subscription_already_active" });
        var plan = ReceptionistStore.FindPlan(req?.Plan ?? "starter", req?.Country);
        if (plan == null) return BadRequest(new { error = "plan_not_available_for_country" });

        var country = req?.Country ?? plan.Country ?? tenant.Country ?? "BR";
        var customer = await GetOrCreateTenantStripeCustomerAsync(tenant, req?.Email, ct);
        tenant.Country = ReceptionistStore.NormalizeCountry(country) ?? tenant.Country;
        tenant.StripePriceId = plan.StripePriceId;
        ReceptionistStore.Instance.SaveTenant(tenant);

        var metadata = new Dictionary<string, string>
        {
            ["tenant_id"] = tenantId,
            ["plan_id"] = plan.Id,
            ["country"] = country
        };
        var sessionService = new Stripe.Checkout.SessionService(CreateStripeClient());
        var session = await sessionService.CreateAsync(new Stripe.Checkout.SessionCreateOptions
        {
            Mode = "subscription",
            Customer = customer.Id,
            ClientReferenceId = tenantId,
            SuccessUrl = "https://api-mobile-eu.propertiesplatform.com/health?checkout=success",
            CancelUrl = "https://api-mobile-eu.propertiesplatform.com/health?checkout=cancel",
            LineItems = new List<Stripe.Checkout.SessionLineItemOptions>
            {
                new() { Quantity = 1, Price = plan.StripePriceId }
            },
            Metadata = metadata,
            SubscriptionData = new Stripe.Checkout.SessionSubscriptionDataOptions
            {
                Metadata = new Dictionary<string, string>(metadata)
            }
        }, cancellationToken: ct);

        return Ok(new { tenantId, planId = plan.Id, sessionId = session.Id, url = session.Url });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/pix")]
    [ReceptionistTenantAuthorize]
    public async Task<IActionResult> CreatePix([FromRoute] string tenantId,
        [FromBody] ReceptionistPixRequest req, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "tenant_not_found" });
        if (HasActivePaidPlanOrRecurringSubscription(tenant))
            return Conflict(new { error = "recurring_subscription_already_active" });
        var country = req?.Country ?? tenant.Country ?? "BR";
        var plan = ReceptionistStore.FindPlan(req?.Plan ?? "starter", country);
        var taxId = new string((req?.TaxId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (plan == null || string.IsNullOrWhiteSpace(req?.PayerName)
            || string.IsNullOrWhiteSpace(req.PayerEmail) || !req.PayerEmail.Contains("@")
            || (taxId.Length != 11 && taxId.Length != 14))
            return BadRequest(new { error = "pix_payer_or_plan_invalid" });
        if (!string.Equals(plan.Currency, "brl", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "pix_available_only_in_brazil" });

        try
        {
            var customer = await GetOrCreateTenantStripeCustomerAsync(tenant, req.PayerEmail, ct);
            tenant.Country = "BR";
            tenant.StripePriceId = plan.StripePriceId;
            ReceptionistStore.Instance.SaveTenant(tenant);

            var options = new Stripe.PaymentIntentCreateOptions
            {
                Amount = plan.AmountMinor,
                Currency = "brl",
                Customer = customer.Id,
                PaymentMethodTypes = new List<string> { "pix" },
                Confirm = true,
                Description = $"ServiceApp AI Receptionist - {plan.Name} ({plan.Minutes} min)",
                Metadata = new Dictionary<string, string>
                {
                    ["purpose"] = "receptionist_subscription",
                    ["tenant_id"] = tenantId,
                    ["plan_id"] = plan.Id,
                    ["country"] = "BR",
                    ["price_id"] = plan.StripePriceId,
                    ["method"] = "pix",
                    ["tax_id"] = taxId
                }
            };
            options.AddExtraParam("payment_method_data[type]", "pix");
            options.AddExtraParam("payment_method_data[billing_details][name]", req.PayerName.Trim());
            options.AddExtraParam("payment_method_data[billing_details][email]", req.PayerEmail.Trim());

            var intent = await new Stripe.PaymentIntentService(CreateStripeClient())
                .CreateAsync(options, cancellationToken: ct);
            var qr = intent.RawJObject?["next_action"]?["pix_display_qr_code"];
            return Ok(new
            {
                tenantId,
                planId = plan.Id,
                status = intent.Status,
                paymentIntentId = intent.Id,
                pixCode = qr?["data"]?.ToString() ?? string.Empty,
                qrImageUrl = qr?["image_url_png"]?.ToString() ?? qr?["image_url_svg"]?.ToString(),
                expiresAt = qr?["expires_at"]?.ToObject<long?>(),
                amountMinor = intent.Amount,
                currency = intent.Currency?.ToUpperInvariant()
            });
        }
        catch (StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "stripe_pix_payment_creation_failed" });
        }
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/verify")]
    [ReceptionistTenantAuthorize]
    public async Task<IActionResult> VerifyPayment([FromRoute] string tenantId,
        [FromBody] ReceptionistVerifyPaymentRequest req, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "tenant_not_found" });
        if (req == null || (string.IsNullOrWhiteSpace(req.PaymentIntentId)
            && string.IsNullOrWhiteSpace(req.SubscriptionId)))
            return BadRequest(new { error = "payment_reference_required" });

        try
        {
            var stripe = CreateStripeClient();
            if (!string.IsNullOrWhiteSpace(req.SubscriptionId))
            {
                var subscription = await new Stripe.SubscriptionService(stripe)
                    .GetAsync(req.SubscriptionId.Trim(), cancellationToken: ct);
                var subscriptionTenant = subscription.Metadata != null
                    && subscription.Metadata.TryGetValue("tenant_id", out var linkedTenant)
                    ? linkedTenant : null;
                if ((!string.IsNullOrWhiteSpace(subscriptionTenant)
                        && !string.Equals(subscriptionTenant, tenant.TenantId, StringComparison.Ordinal))
                    || (string.IsNullOrWhiteSpace(subscriptionTenant)
                        && (string.IsNullOrWhiteSpace(tenant.StripeCustomerId)
                            || !string.Equals(subscription.CustomerId, tenant.StripeCustomerId, StringComparison.Ordinal))))
                    return Conflict(new { error = "stripe_subscription_tenant_mismatch" });
                if (!string.IsNullOrWhiteSpace(tenant.StripeCustomerId)
                    && !string.Equals(tenant.StripeCustomerId, subscription.CustomerId, StringComparison.Ordinal))
                    return Conflict(new { error = "stripe_subscription_customer_mismatch" });

                if (!tenant.CanApplyStripeSubscriptionEvent(subscription.Id))
                    return Conflict(new { error = "stale_stripe_subscription" });

                var status = subscription.Status ?? "unknown";
                if (status != "active" && status != "trialing")
                    return StatusCode(StatusCodes.Status402PaymentRequired,
                        new { tenantId, verified = false, status });

                var item = subscription.Items?.Data?.FirstOrDefault();
                var plan = ReceptionistStore.FindPlanByPriceId(item?.Price?.Id);
                if (plan == null || (subscription.CurrentPeriodEnd <= DateTime.MinValue)
                    || subscription.CurrentPeriodEnd.ToUniversalTime() <= DateTime.UtcNow)
                    return BadRequest(new { error = "subscription_plan_or_paid_period_invalid" });
                if (!string.IsNullOrWhiteSpace(req.Plan)
                    && !string.Equals(req.Plan, plan.Id, StringComparison.OrdinalIgnoreCase))
                    return Conflict(new { error = "subscription_plan_mismatch" });

                var paidUntil = subscription.CurrentPeriodEnd.ToUniversalTime();
                var isNewPeriod = !tenant.PaidUntilUtc.HasValue
                    || paidUntil > tenant.PaidUntilUtc.Value.AddMinutes(1);
                tenant.StripeCustomerId = subscription.CustomerId ?? tenant.StripeCustomerId;
                tenant.StripeSubscriptionId = subscription.Id;
                tenant.HasNativeOneOffPlan = false;
                tenant.SubscriptionStatus = status;
                tenant.CancelAtPeriodEnd = subscription.CancelAtPeriodEnd;
                ActivatePlan(tenant, plan, paidUntil, isNewPeriod,
                    (string)subscription.Metadata?["country"] ?? req.Country ?? tenant.Country);
                return Ok(new { tenantId, verified = true, status, paidUntilUtc = paidUntil });
            }

            var intent = await new Stripe.PaymentIntentService(stripe)
                .GetAsync(req.PaymentIntentId.Trim(), cancellationToken: ct);
            if (!string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
                return StatusCode(StatusCodes.Status402PaymentRequired,
                    new { tenantId, verified = false, status = intent.Status });

            var metadata = intent.Metadata;
            if (metadata == null
                || !metadata.TryGetValue("purpose", out var purpose)
                || !string.Equals(purpose, "receptionist_subscription", StringComparison.OrdinalIgnoreCase)
                || !metadata.TryGetValue("tenant_id", out var paymentTenantId)
                || !string.Equals(paymentTenantId, tenant.TenantId, StringComparison.Ordinal))
                return Conflict(new { error = "stripe_payment_tenant_or_purpose_mismatch" });

            var planId = metadata.TryGetValue("plan_id", out var paymentPlanId) ? paymentPlanId : null;
            var country = metadata.TryGetValue("country", out var paymentCountry)
                ? paymentCountry : req.Country ?? tenant.Country ?? "BR";
            var paymentPlan = ReceptionistStore.FindPlan(planId, country);
            if (paymentPlan == null
                || intent.Amount != paymentPlan.AmountMinor
                || !string.Equals(intent.Currency, paymentPlan.Currency, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(req.Plan)
                    && !string.Equals(req.Plan, paymentPlan.Id, StringComparison.OrdinalIgnoreCase)))
                return Conflict(new { error = "stripe_payment_amount_or_plan_mismatch" });

            if (!string.IsNullOrWhiteSpace(tenant.StripeCustomerId)
                && !string.Equals(tenant.StripeCustomerId, intent.CustomerId, StringComparison.Ordinal))
                return Conflict(new { error = "stripe_payment_customer_mismatch" });

            if (!tenant.TryMarkPaymentIntentApplied(intent.Id))
                return Ok(new
                {
                    tenantId,
                    verified = true,
                    status = "already_processed",
                    active = tenant.HasActiveEntitlement(DateTime.UtcNow)
                });

            tenant.StripeCustomerId = intent.CustomerId ?? tenant.StripeCustomerId;
            tenant.Country = ReceptionistStore.NormalizeCountry(country) ?? tenant.Country;
            tenant.StripePriceId = paymentPlan.StripePriceId;
            ActivatePlan(tenant, paymentPlan, DateTime.UtcNow.AddMonths(1), true, country);
            return Ok(new { tenantId, verified = true, status = "active", paidUntilUtc = tenant.PaidUntilUtc });
        }
        catch (StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "stripe_payment_verification_failed" });
        }
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/cancel")]
    [ReceptionistTenantAuthorize]
    public async Task<IActionResult> CancelSubscription([FromRoute] string tenantId, CancellationToken ct)
    {
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null) return NotFound(new { error = "tenant_not_found" });
        var hasNativePaidPeriod = !string.IsNullOrWhiteSpace(tenant.PlanId)
            && !string.Equals(tenant.PlanId, "free", StringComparison.OrdinalIgnoreCase)
            && tenant.PaidUntilUtc.HasValue && tenant.PaidUntilUtc.Value > DateTime.UtcNow;
        var isOneOffPayment = !string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId)
            && tenant.StripeSubscriptionId.StartsWith("pi_", StringComparison.Ordinal);
        var isNativeOneOffPlan = tenant.HasNativeOneOffPlan || isOneOffPayment
            || (string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId)
                && tenant.ProcessedStripePaymentIntentIds != null
                && tenant.ProcessedStripePaymentIntentIds.Count > 0);
        if (isNativeOneOffPlan)
        {
            if (!hasNativePaidPeriod)
                return Conflict(new { error = "active_paid_period_not_found" });
            tenant.CancelAtPeriodEnd = true;
            ReceptionistStore.Instance.SaveTenant(tenant);
            return Ok(new
            {
                tenantId,
                cancelled = true,
                cancelAtPeriodEnd = true,
                serviceActiveUntilUtc = tenant.PaidUntilUtc
            });
        }

        if (string.IsNullOrWhiteSpace(tenant.StripeSubscriptionId))
            return Conflict(new { error = "active_stripe_subscription_not_found" });

        try
        {
            var service = new Stripe.SubscriptionService(CreateStripeClient());
            var current = await service.GetAsync(tenant.StripeSubscriptionId, cancellationToken: ct);
            var tenantMetadata = current.Metadata != null && current.Metadata.TryGetValue("tenant_id", out var linkedTenant)
                ? linkedTenant : null;
            var customerId = current.CustomerId;
            if ((!string.IsNullOrWhiteSpace(tenantMetadata) &&
                    !string.Equals(tenantMetadata, tenant.TenantId, StringComparison.Ordinal))
                || (string.IsNullOrWhiteSpace(tenantMetadata)
                    && !string.IsNullOrWhiteSpace(tenant.StripeCustomerId)
                    && !string.Equals(customerId, tenant.StripeCustomerId, StringComparison.Ordinal)))
                return Conflict(new { error = "stripe_subscription_tenant_mismatch" });

            if (current.Status == "canceled" || current.Status == "incomplete_expired")
                return Conflict(new { error = "subscription_already_ended" });

            var updated = current.CancelAtPeriodEnd
                ? current
                : await service.UpdateAsync(current.Id,
                    new Stripe.SubscriptionUpdateOptions { CancelAtPeriodEnd = true },
                    cancellationToken: ct);

            tenant.CancelAtPeriodEnd = updated.CancelAtPeriodEnd;
            tenant.SubscriptionStatus = updated.Status;
            if (updated.CurrentPeriodEnd > DateTime.MinValue)
            {
                var paidUntil = updated.CurrentPeriodEnd.ToUniversalTime();
                tenant.PaidUntilUtc = paidUntil;
                tenant.CurrentPeriodEndUtc = paidUntil;
            }
            ReceptionistStore.Instance.SaveTenant(tenant);

            return Ok(new
            {
                tenantId,
                cancelled = true,
                cancelAtPeriodEnd = tenant.CancelAtPeriodEnd,
                serviceActiveUntilUtc = tenant.PaidUntilUtc
            });
        }
        catch (Stripe.StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "stripe_subscription_cancellation_failed" });
        }
    }

    [HttpPost]
    [Route("/api/billing/webhook")]
    [Route("/api/billing/stripe-webhook")]
    public async Task<IActionResult> StripeWebhook()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var webhookSecret = cfg["AppSettings:StripeWebhookSecret"]
            ?? cfg["Stripe:WebhookSecret"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripeWebhookSecret")
            ?? Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET");

        if (string.IsNullOrWhiteSpace(webhookSecret)
            || webhookSecret.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase)
            || webhookSecret.TrimStart().StartsWith("__", StringComparison.Ordinal))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "stripe_webhook_secret_not_configured" });
        }

        var signature = Request.Headers["Stripe-Signature"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(signature))
            return BadRequest(new { error = "stripe_signature_missing" });

        using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
        var payload = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(payload))
            return BadRequest(new { error = "stripe_payload_empty" });

        Stripe.Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(payload, signature, webhookSecret, EventUtility.DefaultTimeTolerance, false);
        }
        catch (StripeException)
        {
            return BadRequest(new { error = "stripe_signature_invalid" });
        }
        catch (Exception)
        {
            return BadRequest(new { error = "stripe_payload_invalid" });
        }

        try
        {
            var stripeObject = JObject.Parse(payload)["data"]?["object"] as JObject;
            if (stripeObject == null) return Ok();
            switch (stripeEvent.Type)
            {
                case "invoice.paid":
                case "invoice.payment_failed":
                    HandleInvoiceEvent(stripeEvent.Type, stripeObject);
                    break;
                case "customer.subscription.created":
                case "customer.subscription.updated":
                case "customer.subscription.deleted":
                case "customer.subscription.paused":
                case "customer.subscription.resumed":
                    HandleSubscriptionEvent(stripeEvent.Type, stripeObject);
                    break;
                case "payment_intent.succeeded":
                case "payment_intent.payment_failed":
                    HandlePaymentIntentEvent(stripeEvent.Type, stripeObject);
                    break;
            }
            return Ok();
        }
        catch (Exception)
        {
            // Stripe retries non-2xx webhook responses. Do not acknowledge a
            // billing event if tenant state could not be persisted.
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = "receptionist_billing_event_processing_failed" });
        }
    }

    private static ReceptionistTenantRecord TenantFromStripeObject(JObject obj)
    {
        var customerToken = obj["customer"];
        var customerId = customerToken?.Type == JTokenType.Object
            ? (string)customerToken["id"] : (string)customerToken;
        var tenantId = (string)obj["metadata"]?["tenant_id"];
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            var byMetadata = ReceptionistStore.Instance.GetTenant(tenantId);
            if (byMetadata != null)
            {
                if (!string.IsNullOrWhiteSpace(customerId)
                    && !string.IsNullOrWhiteSpace(byMetadata.StripeCustomerId)
                    && !string.Equals(customerId, byMetadata.StripeCustomerId, StringComparison.Ordinal))
                    return null;
                return byMetadata;
            }
        }

        var subscriptionId = (string)obj["subscription"];
        if (string.IsNullOrWhiteSpace(subscriptionId) &&
            string.Equals((string)obj["object"], "subscription", StringComparison.OrdinalIgnoreCase))
            subscriptionId = (string)obj["id"];
        var bySubscription = ReceptionistStore.Instance.FindTenantByStripeSubscriptionId(subscriptionId);
        if (bySubscription != null) return bySubscription;
        return ReceptionistStore.Instance.FindTenantByStripeCustomerId(customerId);
    }

    private static ReceptionistPlanDto PlanFromInvoice(JObject invoice)
    {
        var lines = invoice["lines"]?["data"] as JArray;
        if (lines == null) return null;
        foreach (var line in lines)
        {
            var priceId = (string)line["price"]?["id"] ??
                (string)line["pricing"]?["price_details"]?["price"];
            var plan = ReceptionistStore.FindPlanByPriceId(priceId);
            if (plan != null) return plan;
        }
        return null;
    }

    private static void ActivatePlan(ReceptionistTenantRecord tenant, ReceptionistPlanDto plan,
        DateTime? periodEndUtc, bool resetMinutes, string country = null)
    {
        tenant.PlanId = plan.Id;
        tenant.MinutesLimit = plan.Minutes;
        if (resetMinutes) tenant.MinutesUsed = 0;
        tenant.PaymentFailed = false;
        var normalizedCountry = ReceptionistStore.NormalizeCountry(country) ??
            ReceptionistStore.NormalizeCountry(plan.Country);
        if (normalizedCountry != null) tenant.Country = normalizedCountry;
        tenant.Region = plan.Region;
        tenant.StripePriceId = plan.StripePriceId;
        if (periodEndUtc.HasValue)
        {
            tenant.PaidUntilUtc = periodEndUtc.Value;
            tenant.CurrentPeriodEndUtc = periodEndUtc.Value;
        }
        ReceptionistStore.Instance.SaveTenant(tenant);
    }

    private static DateTime? UnixToUtc(JToken token)
    {
        if (token == null || token.Type == JTokenType.Null) return null;
        if (!long.TryParse(token.ToString(), out var seconds) || seconds <= 0) return null;
        return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
    }

    private static void HandleInvoiceEvent(string type, JObject invoice)
    {
        var tenant = TenantFromStripeObject(invoice);
        var plan = PlanFromInvoice(invoice);
        if (tenant == null || plan == null) return;
        var invoiceSubscriptionId = (string)invoice["subscription"];
        if (!tenant.CanApplyStripeSubscriptionEvent(invoiceSubscriptionId)) return;
        var currency = (string)invoice["currency"];
        if (!string.Equals(currency, plan.Currency, StringComparison.OrdinalIgnoreCase)) return;

        if (type == "invoice.paid")
        {
            var amountPaid = invoice["amount_paid"]?.ToObject<long>() ?? 0;
            if (amountPaid < 0) return;
            var lines = invoice["lines"]?["data"] as JArray;
            DateTime? periodEnd = lines != null && lines.Count > 0
                ? UnixToUtc(lines[0]?["period"]?["end"]) : null;
            // A paid invoice without a verifiable future billing period must
            // not manufacture an extra month of receptionist access.
            if (!periodEnd.HasValue || periodEnd.Value <= DateTime.UtcNow) return;
            var isNewPeriod = !tenant.PaidUntilUtc.HasValue ||
                periodEnd.Value > tenant.PaidUntilUtc.Value.AddMinutes(1);
            tenant.StripeSubscriptionId = (string)invoice["subscription"] ?? tenant.StripeSubscriptionId;
            tenant.HasNativeOneOffPlan = false;
            tenant.StripeCustomerId = (string)invoice["customer"] ?? tenant.StripeCustomerId;
            tenant.SubscriptionStatus = "active";
            var invoiceCountry = (string)invoice["metadata"]?["country"] ?? tenant.Country;
            ActivatePlan(tenant, plan, periodEnd, isNewPeriod, invoiceCountry);
            return;
        }

        tenant.SubscriptionStatus = "past_due";
        tenant.ApplyPaymentFailure(DateTime.UtcNow);
        ReceptionistStore.Instance.SaveTenant(tenant);
    }

    private static void HandleSubscriptionEvent(string type, JObject subscription)
    {
        var tenant = TenantFromStripeObject(subscription);
        if (tenant == null) return;
        var incomingSubscriptionId = (string)subscription["id"];
        if (!tenant.CanApplyStripeSubscriptionEvent(incomingSubscriptionId)) return;
        var items = subscription["items"]?["data"] as JArray;
        var priceId = items != null && items.Count > 0
            ? (string)items[0]?["price"]?["id"] : null;
        var plan = ReceptionistStore.FindPlanByPriceId(priceId);
        var status = (string)subscription["status"] ?? "unknown";
        var periodEnd = UnixToUtc(subscription["current_period_end"]);
        tenant.StripeSubscriptionId = (string)subscription["id"] ?? tenant.StripeSubscriptionId;
        tenant.HasNativeOneOffPlan = false;
        tenant.StripeCustomerId = (string)subscription["customer"] ?? tenant.StripeCustomerId;
        tenant.SubscriptionStatus = status;
        tenant.CancelAtPeriodEnd = subscription["cancel_at_period_end"]?.ToObject<bool>() ?? false;

        if (type == "customer.subscription.deleted" || status == "canceled" ||
            status == "incomplete_expired" || status == "unpaid")
        {
            // Stripe's terminal subscription event is authoritative: access
            // has ended. Preserve paid-through dates and all history, but
            // disable tenant-owned AI/SMS/booking/forwarding features.
            tenant.ApplyDeprovisioning();
            ReceptionistStore.Instance.SaveTenant(tenant);
            return;
        }

        if (plan != null && (status == "active" || status == "trialing"))
        {
            if (!periodEnd.HasValue || periodEnd.Value <= DateTime.UtcNow)
            {
                ReceptionistStore.Instance.SaveTenant(tenant);
                return;
            }
            var isNewPeriod = !tenant.PaidUntilUtc.HasValue ||
                periodEnd.Value > tenant.PaidUntilUtc.Value.AddMinutes(1);
            var country = (string)subscription["metadata"]?["country"] ?? tenant.Country;
            ActivatePlan(tenant, plan, periodEnd, isNewPeriod, country);
            return;
        }

        if (status == "past_due" && (!tenant.PaidUntilUtc.HasValue || tenant.PaidUntilUtc.Value <= DateTime.UtcNow))
        {
            tenant.ApplyDeprovisioning();
        }
        ReceptionistStore.Instance.SaveTenant(tenant);
    }

    private static void HandlePaymentIntentEvent(string type, JObject paymentIntent)
    {
        var metadata = paymentIntent["metadata"] as JObject;
        if (!string.Equals((string)metadata?["purpose"], "receptionist_subscription", StringComparison.OrdinalIgnoreCase))
            return;
        var tenantId = (string)metadata?["tenant_id"];
        var planId = (string)metadata?["plan_id"];
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(planId)) return;
        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        var country = (string)metadata["country"] ?? tenant?.Country ?? "BR";
        var plan = ReceptionistStore.FindPlan(planId, country);
        if (tenant == null || plan == null) return;
        var paymentCustomerToken = paymentIntent["customer"];
        var paymentCustomerId = paymentCustomerToken?.Type == JTokenType.Object
            ? (string)paymentCustomerToken["id"] : (string)paymentCustomerToken;
        if (!string.IsNullOrWhiteSpace(tenant.StripeCustomerId)
            && !string.Equals(tenant.StripeCustomerId, paymentCustomerId, StringComparison.Ordinal))
            return;
        var amount = paymentIntent["amount"]?.ToObject<long>() ?? 0;
        if (amount != plan.AmountMinor ||
            !string.Equals((string)paymentIntent["currency"], plan.Currency, StringComparison.OrdinalIgnoreCase)) return;

        if (type == "payment_intent.succeeded")
        {
            var paymentIntentId = (string)paymentIntent["id"];
            // The payment-intent ID remains a durable idempotency marker even
            // after its original paid-through period has expired.
            if (!tenant.TryMarkPaymentIntentApplied(paymentIntentId)) return;
            ActivatePlan(tenant, plan, DateTime.UtcNow.AddMonths(1), true, country);
            return;
        }

        tenant.ApplyPaymentFailure(DateTime.UtcNow);
        ReceptionistStore.Instance.SaveTenant(tenant);
    }

    [HttpPost]
    [HttpGet]
    [Route("/api/twilio/voice")]
    [Route("/api/twilio/voice/{tenantId}")]
    [Route("/api/receptionist/twilio/voice")]
    public async Task<IActionResult> TwilioVoiceWebhook([FromRoute] string tenantId = null)
    {
        if (!await IsTwilioSignatureValidAsync())
        {
            var rejected = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response><Hangup/></Response>";
            return StatusCode(StatusCodes.Status403Forbidden, rejected);
        }

        var form = Request.HasFormContentType ? await Request.ReadFormAsync() : null;
        string ReadValue(string key) => form?[key].FirstOrDefault() ?? Request.Query[key].FirstOrDefault();
        var toNumber = ReadValue("To");
        var forwardedFrom = ReadValue("ForwardedFrom");
        var fromNumber = ReadValue("From") ?? string.Empty;
        var callSid = ReadValue("CallSid") ?? Guid.NewGuid().ToString("D");
        var explicitTenantId = Request.Query["tenantId"].FirstOrDefault() ?? tenantId;

        var tenant = !string.IsNullOrWhiteSpace(explicitTenantId)
            ? ReceptionistStore.Instance.GetTenant(explicitTenantId)
            : (ReceptionistStore.Instance.FindTenantByPhoneNumber(forwardedFrom)
                ?? ReceptionistStore.Instance.FindTenantByPhoneNumber(toNumber));

        if (tenant == null)
            tenant = ReceptionistStore.Instance.ProvisionOrGetByOwner("default-twilio", "ServiceApp", "", toNumber, "pt-BR");

        var subscriptionEnded = string.Equals(tenant.PlanId, "free", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tenant.SubscriptionStatus, "canceled", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tenant.SubscriptionStatus, "unpaid", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tenant.SubscriptionStatus, "incomplete_expired", StringComparison.OrdinalIgnoreCase)
            || (tenant.PaidUntilUtc.HasValue && tenant.PaidUntilUtc.Value <= DateTime.UtcNow);
        var aiAllowed = HasPaidSubscription(tenant) && tenant.Config != null
            && !string.Equals(tenant.Config.Mode, "manual", StringComparison.OrdinalIgnoreCase);
        if (!aiAllowed)
        {
            // After paid access expires, do not forward calls to a paid
            // destination: that could continue generating Twilio charges.
            // Manual forwarding remains available during an active paid period.
            if (!subscriptionEnded && tenant.Config != null
                && !string.IsNullOrWhiteSpace(tenant.Config.TransferNumber))
            {
                var transfer = System.Security.SecurityElement.Escape(tenant.Config.TransferNumber);
                return Content($"<Response><Dial>{transfer}</Dial></Response>", "application/xml");
            }
            return Content("<Response><Hangup/></Response>", "application/xml");
        }

        var host = Request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim();
        if (string.IsNullOrWhiteSpace(host)) host = Request.Host.Value;
        var wsUrl = $"wss://{host}/Areas/api/Receptionist/TwilioMediaStreamHandler.ashx";
        var twiml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response><Connect><Stream url=\"" +
            System.Security.SecurityElement.Escape(wsUrl) + "\">" +
            "<Parameter name=\"tenantId\" value=\"" + System.Security.SecurityElement.Escape(tenant.TenantId) + "\" />" +
            "<Parameter name=\"callerPhone\" value=\"" + System.Security.SecurityElement.Escape(fromNumber) + "\" />" +
            "<Parameter name=\"callSid\" value=\"" + System.Security.SecurityElement.Escape(callSid) + "\" />" +
            "</Stream></Connect></Response>";
        return Content(twiml, "application/xml");
    }

    private async Task<bool> IsTwilioSignatureValidAsync()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var authToken = cfg["Integrations:Twilio:AuthToken"]
            ?? Environment.GetEnvironmentVariable("Integrations__Twilio__AuthToken")
            ?? Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN")
            ?? cfg["TwilioAuthToken"];
        if (string.IsNullOrWhiteSpace(authToken)
            || authToken.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase)
            || authToken.StartsWith("__", StringComparison.Ordinal))
            return HttpContext.RequestServices.GetRequiredService<IWebHostEnvironment>().IsDevelopment();

        var signature = Request.Headers["X-Twilio-Signature"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(signature)) return false;
        var form = Request.HasFormContentType ? await Request.ReadFormAsync() : null;
        var suffix = new StringBuilder();
        if (form != null)
            foreach (var key in form.Keys.OrderBy(x => x, StringComparer.Ordinal))
                suffix.Append(key).Append(form[key].ToString());

        var pathAndQuery = Request.Path + Request.QueryString;
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var host = Request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim();
        if (string.IsNullOrWhiteSpace(host)) host = Request.Host.Value;
        candidates.Add("https://" + host + pathAndQuery);
        candidates.Add("http://" + host + pathAndQuery);
        var publicBase = cfg["AppSettings:HostUrl"] ?? cfg["HostUrl"] ?? Environment.GetEnvironmentVariable("HOST_URL");
        if (Uri.TryCreate(publicBase, UriKind.Absolute, out var publicUri))
            candidates.Add(publicUri.GetLeftPart(UriPartial.Authority) + pathAndQuery);

        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken.Trim()));
        foreach (var candidate in candidates)
        {
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(candidate + suffix));
            var expected = Convert.ToBase64String(hash);
            var left = Encoding.UTF8.GetBytes(expected);
            var right = Encoding.UTF8.GetBytes(signature.Trim());
            if (left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right))
                return true;
        }
        return false;
    }

    [HttpPost]
    [Route("/api/twilio/status")]
    [Route("/api/receptionist/twilio/status")]
    public async Task<IActionResult> TwilioStatusWebhook()
    {
        if (!await IsTwilioSignatureValidAsync())
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "invalid_twilio_signature" });

        var form = Request.HasFormContentType ? await Request.ReadFormAsync() : null;
        string ReadValue(string key) => form?[key].FirstOrDefault() ?? Request.Query[key].FirstOrDefault();
        var tenantId = ReadValue("tenantId");
        var callSid = ReadValue("CallSid");
        var callStatus = (ReadValue("CallStatus") ?? string.Empty).Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(callSid))
            return BadRequest(new { error = "missing_tenant_or_call_id" });

        // The mobile receptionist UI uses the stable states answered/missed/callback.
        // Twilio's terminal delivery states are normalized to that existing contract.
        var normalizedStatus = callStatus switch
        {
            "no-answer" or "busy" or "failed" or "canceled" => "missed",
            "completed" or "in-progress" or "ringing" or "queued" or "initiated" => "answered",
            _ => null
        };
        if (normalizedStatus == null)
            return BadRequest(new { error = "unsupported_call_status" });

        var updated = ReceptionistStore.Instance.UpdateCallStatus(tenantId, callSid, normalizedStatus);
        return updated ? Ok(new { received = true, updated = true }) : Ok(new { received = true, updated = false });
    }
}
