using System.Net;
using Newtonsoft.Json.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

public class PaymentController : ApiControllerBase
{
    private readonly IPaymentRepository _paymentRepository;
    private readonly IAccountRepository _accountRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly ICampaignNotificationsRepository _campaignNotificationsRepository;

    public PaymentController(
        IPaymentRepository paymentRepository,
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        ICampaignNotificationsRepository campaignNotificationsRepository)
    {
        _paymentRepository = paymentRepository;
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _campaignNotificationsRepository = campaignNotificationsRepository;
    }

    private string GetStripeCustomerId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId)) return null;
        return _accountRepository.GetUserData(contactId, Culture)?.StripeCustomerId;
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/create-payment-intent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] BeginPaymentRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var customerId = GetStripeCustomerId();
        var result = await _paymentRepository.CreatePaymentIntentAsync(customerId, request, ct);
        return Ok(result);
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/use-payment-intent/{paymentIntentId}")]
    public async Task<IActionResult> UsePaymentIntent([FromRoute] string paymentIntentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var result = await _paymentRepository.ConfirmPaymentIntentAsync(paymentIntentId, ct);
        return Ok(result);
    }

    private string GetStripePublishableKey()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var candidates = new[]
        {
            cfg["AppSettings:Stripe_Publishable_Key"],
            cfg["AppSettings:StripePublishableKey"],
            cfg["Stripe_Publishable_Key"],
            cfg["StripePublishableKey"],
            Environment.GetEnvironmentVariable("AppSettings__Stripe_Publishable_Key"),
            Environment.GetEnvironmentVariable("AppSettings__StripePublishableKey"),
            Environment.GetEnvironmentVariable("Stripe_Publishable_Key"),
            Environment.GetEnvironmentVariable("StripePublishableKey"),
            Environment.GetEnvironmentVariable("STRIPE_PUBLISHABLE_KEY")
        };
        return candidates.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;
    }

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    private static readonly Dictionary<string, long> PromotionMinimumTotalMinor = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EUR"] = 250, ["USD"] = 250, ["CAD"] = 250, ["GBP"] = 250,
        ["PLN"] = 1000, ["MXN"] = 5000, ["BRL"] = 500
    };

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/promotion-quote")]
    public async Task<IActionResult> GetPromotionQuote([FromBody] PromotionQuoteRequest request, CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return Unauthorized();

        var countryCode = RoyalApps.Areas.api.Receptionist.ReceptionistStore.NormalizeCountry(
            _accountRepository.GetCountryCode(contactId));
        var price = await _paymentRepository.FindPromotionPriceAsync(countryCode, ct);
        if (price == null)
        {
            return Ok(new
            {
                paymentRequired = false,
                paymentAvailable = false,
                unitAmountMinor = 0L,
                totalAmountMinor = 0L,
                minimumTotalAmountMinor = 0L,
                currency = "EUR",
                currencyDecimals = 2,
                minRecipients = Constants_PromoteMinRecipients
            });
        }

        var recipientCount = request?.RecipientCount is > 0
            ? Math.Min(request.RecipientCount.Value, 10000)
            : Constants_PromoteMinRecipients;

        var currency = price.Currency;
        var currencyUpper = currency.ToUpperInvariant();
        var unitMinor = price.UnitAmountMinor;
        var totalMinor = unitMinor * recipientCount;
        var minimumTotal = PromotionMinimumTotalMinor.TryGetValue(currencyUpper, out var floor) ? floor : 0L;
        var decimals = ZeroDecimalCurrencies.Contains(currency) ? 0 : 2;
        var minRecipients = unitMinor > 0 && minimumTotal > 0
            ? (int)Math.Max(Constants_PromoteMinRecipients, (long)Math.Ceiling((double)minimumTotal / unitMinor))
            : Constants_PromoteMinRecipients;

        return Ok(new
        {
            paymentRequired = true,
            paymentAvailable = true,
            unitAmountMinor = unitMinor,
            totalAmountMinor = totalMinor,
            minimumTotalAmountMinor = minimumTotal,
            currency = currencyUpper,
            currencyRaw = currency,
            currencyDecimals = decimals,
            priceId = price.PriceId,
            productId = price.ProductId,
            recipientCount,
            minRecipients
        });
    }

    private const int Constants_PromoteMinRecipients = 10;

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/create-promotion-payment-intent")]
    public async Task<IActionResult> CreatePromotionPaymentIntent([FromBody] SendServicePromotionRequest request, CancellationToken ct)
    {
        if (request == null || !request.ServiceTypeId.HasValue || request.ServiceTypeId == Guid.Empty)
            return BadRequest(new { error = "ServiceTypeId is required." });
        if (!double.IsFinite(request.RadiusKm) || request.RadiusKm <= 0)
            return BadRequest(new { error = "RadiusKm must be greater than zero." });
        if (request.MaxRecipients.HasValue && request.MaxRecipients.Value <= 0)
            return BadRequest(new { error = "MaxRecipients must be greater than zero." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return Unauthorized();

        var countryCode = RoyalApps.Areas.api.Receptionist.ReceptionistStore.NormalizeCountry(
            _accountRepository.GetCountryCode(contactId));
        var price = await _paymentRepository.FindPromotionPriceAsync(countryCode, ct);
        if (price == null)
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = "No Stripe service promotion product is configured for the provider country." });

        var resolvedCount = _campaignNotificationsRepository.CountPromotionRecipients(contactId, request.RadiusKm);
        var billableCount = Math.Min(request.MaxRecipients ?? resolvedCount, resolvedCount);
        billableCount = Math.Min(billableCount, 10000);
        if (billableCount <= 0)
            return BadRequest(new { error = "Brak odbiorców promocji w wybranym promieniu." });

        var amountMinor = price.UnitAmountMinor * billableCount;
        var currency = price.Currency;
        var customerId = GetStripeCustomerId();
        var promotionId = Guid.NewGuid();
        var validUntil = DateTime.UtcNow.AddDays(5);
        var description = (request.Message ?? string.Empty).Trim();
        if (description.Length > 500) description = description[..500];

        var metadata = new Dictionary<string, string>
        {
            ["purpose"] = "service_promotion",
            ["promotion_id"] = promotionId.ToString("D"),
            ["provider_id"] = contactId.ToString("D"),
            ["service_id"] = request.ServiceTypeId.Value.ToString("D"),
            ["description"] = description,
            ["radius_km"] = request.RadiusKm.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["max_recipients"] = billableCount.ToString(),
            ["valid_until"] = validUntil.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        };

        Stripe.StripeException stripeError = null;
        Stripe.PaymentIntent intent = null;
        try
        {
            intent = await _paymentRepository.CreatePromotionPaymentIntentAsync(
                customerId, amountMinor, currency, "ServiceApp Promotion", metadata, ct);
        }
        catch (Stripe.StripeException ex)
        {
            stripeError = ex;
        }
        if (intent == null)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { error = stripeError?.Message ?? "Unable to create promotion payment intent." });
        }

        string ephemeralKeySecret = string.Empty;
        try
        {
            ephemeralKeySecret = await _paymentRepository.CreateEphemeralKeyAsync(customerId, ct);
        }
        catch (Stripe.StripeException) { /* PaymentSheet still works without saved-card access */ }

        return Ok(new
        {
            promotionId = promotionId.ToString("D"),
            id = intent.Id,
            paymentIntentId = intent.Id,
            clientSecret = intent.ClientSecret,
            paymentIntentClientSecret = intent.ClientSecret,
            status = intent.Status,
            amountMinor = intent.Amount,
            totalAmountMinor = intent.Amount,
            unitAmountMinor = price.UnitAmountMinor,
            currency = (intent.Currency ?? currency).ToUpperInvariant(),
            currencyDecimals = ZeroDecimalCurrencies.Contains(currency) ? 0 : 2,
            recipientsCount = resolvedCount,
            billableRecipients = billableCount,
            priceId = price.PriceId,
            productId = price.ProductId,
            validUntil = validUntil,
            customer = string.IsNullOrWhiteSpace(customerId)
                ? null
                : new { id = customerId, ephemeralKeySecret },
            publishableKey = GetStripePublishableKey()
        });
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/verify-promotion-payment")]
    public async Task<IActionResult> VerifyPromotionPayment([FromBody] PromotionPaymentVerifyRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PromotionId) || string.IsNullOrWhiteSpace(request.PaymentIntentId))
            return BadRequest(new { error = "promotionId and paymentIntentId are required." });
        if (!Guid.TryParse(request.PromotionId, out var promotionId))
            return BadRequest(new { error = "promotionId must be a GUID." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return Unauthorized();

        Stripe.PaymentIntent intent;
        try
        {
            intent = await _paymentRepository.GetPaymentIntentAsync(request.PaymentIntentId, ct);
        }
        catch (Stripe.StripeException)
        {
            return NotFound(new { error = "Payment intent not found." });
        }

        var metadata = intent.Metadata ?? new Dictionary<string, string>();
        var isPromotion = metadata.TryGetValue("purpose", out var purpose)
            && purpose == "service_promotion";
        var matchesPromotion = metadata.TryGetValue("promotion_id", out var pid) && pid == promotionId.ToString("D");
        var matchesProvider = metadata.TryGetValue("provider_id", out var prid) && prid == contactId.ToString("D");
        if (!isPromotion || !matchesPromotion || !matchesProvider)
            return BadRequest(new { error = "Payment intent does not belong to this promotion." });

        if (!string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            var pendingStatus = intent.Status is "processing" or "requires_capture"
                ? "dispatching"
                : "payment_pending";
            return Ok(new { paid = false, status = pendingStatus });
        }

        return await DispatchVerifiedPromotionAsync(intent.Id, contactId, promotionId, false, ct);
    }

    // Same post-payment path for mobile verification and signed Stripe events.
    // The lock avoids duplicate dispatch inside an API instance.
    private static readonly SemaphoreSlim[] PromotionLocks =
        Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private async Task<IActionResult> DispatchVerifiedPromotionAsync(string intentId, Guid contactId, Guid promotionId, bool fromWebhook, CancellationToken ct)
    {
        var gate = PromotionLocks[(promotionId.GetHashCode() & int.MaxValue) % PromotionLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            var intent = await _paymentRepository.GetPaymentIntentAsync(intentId, ct);
            var metadata = intent.Metadata ?? new Dictionary<string, string>();
            if (intent.Status != "succeeded" || metadata.GetValueOrDefault("purpose") != "service_promotion" ||
                metadata.GetValueOrDefault("provider_id") != contactId.ToString("D") ||
                metadata.GetValueOrDefault("promotion_id") != promotionId.ToString("D"))
                return BadRequest(new { error = "Promotion payment is not confirmed." });
            int? maxRecipients = int.TryParse(metadata.GetValueOrDefault("max_recipients"), out var mr) && mr > 0 ? mr : null;
            if (metadata.TryGetValue("promotion_dispatched_utc", out var dispatchedAt) && !string.IsNullOrWhiteSpace(dispatchedAt))
                return PromotionDispatchResponse(_campaignNotificationsRepository.GetCampaignResult(promotionId), maxRecipients);
    
            Guid? serviceId = null;
            if (metadata.TryGetValue("service_id", out var sid) && Guid.TryParse(sid, out var parsedSid))
                serviceId = parsedSid;
            double radiusKm = double.TryParse(metadata.GetValueOrDefault("radius_km"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : 10d;
            var description = metadata.GetValueOrDefault("description") ?? string.Empty;
    
            DateTimeOffset? expiresUtc = DateTimeOffset.TryParse(metadata.GetValueOrDefault("valid_until"), out var expires) ? expires : null;
            if (expiresUtc.HasValue && expiresUtc.Value <= DateTimeOffset.UtcNow)
                return Ok(new { paid = true, status = "expired", notificationsSent = 0 });
            var result = await _campaignNotificationsRepository.DispatchPromotionAsync(
                contactId, serviceId, description, radiusKm, maxRecipients, promotionId, Culture, ct, expiresUtc);
    
            if (result.TargetedContacts > 0 && result.AcceptedContacts == (maxRecipients ?? result.TargetedContacts))
            try
            {
                await _paymentRepository.UpdatePaymentIntentMetadataAsync(intent.Id, new Dictionary<string, string>
                {
                    ["promotion_dispatched_utc"] = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["promotion_campaign_id"] = result.CampaignId.ToString("D")
                }, ct);
            }
            catch (Stripe.StripeException) { /* dispatch already happened; metadata flag is best-effort */ }
    
            if (fromWebhook && result.AcceptedContacts < (maxRecipients ?? Math.Max(1, result.TargetedContacts)))
                return StatusCode(503, new { received = false, status = "promotion_dispatch_incomplete" });
            return PromotionDispatchResponse(result, maxRecipients);
        }
        finally { gate.Release(); }
    }

    private IActionResult PromotionDispatchResponse(RoyalApps.Areas.api.Models.NotificationsModel.NotificationCampaignResult result, int? paidRecipients) => Ok(new
    {
        paid = true,
        status = result.AcceptedContacts == 0 ? "delivery_failed" : result.AcceptedContacts == (paidRecipients ?? result.TargetedContacts) ? "sent" : "partial",
        notificationsSent = result.AcceptedContacts,
        notificationsTargeted = paidRecipients ?? result.TargetedContacts,
        notificationsResolved = result.TargetedContacts,
        notificationsFailed = result.FailedContacts,
        notificationsNoDevice = result.NoDeviceContacts,
        inboxCount = result.InboxRecordsCreated,
        campaignId = result.CampaignId.ToString("D")
    });

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Payment/webhook")]
    public async Task<IActionResult> StripeWebhook([FromServices] IConfiguration configuration, CancellationToken ct)
    {
        // This signing secret belongs specifically to /api/Payment/webhook.
        // Never reuse the AI Receptionist endpoint's signing secret.
        var secret = configuration["AppSettings:StripeMobileWebhookSecret"]
            ?? configuration["PromotionWebhookSigningSecretLive"]
            ?? Environment.GetEnvironmentVariable("STRIPE_MOBILE_WEBHOOK_SECRET");
        if (string.IsNullOrWhiteSpace(secret))
            return StatusCode(503, new { error = "Mobile webhook signing secret is not configured." });
        string payload;
        using (var reader = new StreamReader(Request.Body))
            payload = await reader.ReadToEndAsync(ct);
        JObject data;
        try
        {
            Stripe.EventUtility.ConstructEvent(payload, Request.Headers["Stripe-Signature"].ToString(), secret,
                throwOnApiVersionMismatch: false);
            data = JObject.Parse(payload);
        }
        catch (Exception)
        {
            return BadRequest(new { error = "Invalid Stripe webhook signature or payload." });
        }

        if ((string)data["type"] != "payment_intent.succeeded")
            return Ok(new { received = true });
        var payment = data["data"]?["object"];
        if ((string)payment?["metadata"]?["purpose"] != "service_promotion")
            return Ok(new { received = true }); // No changes to any other payment flow.
        if (!Guid.TryParse((string)payment?["metadata"]?["provider_id"], out var contactId) ||
            !Guid.TryParse((string)payment?["metadata"]?["promotion_id"], out var promotionId) ||
            string.IsNullOrWhiteSpace((string)payment?["id"]))
            return BadRequest(new { error = "Invalid promotion metadata." });

        return await DispatchVerifiedPromotionAsync((string)payment["id"], contactId, promotionId, true, ct);
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/list-payment-methods")]
    public async Task<IActionResult> GetListPaymentMethods(CancellationToken ct)
    {
        var customerId = GetStripeCustomerId();
        if (string.IsNullOrWhiteSpace(customerId))
            return Ok(Array.Empty<object>());

        var result = await _paymentRepository.ListPaymentMethodsAsync(customerId, ct);
        return Ok(result);
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/info-credit-card")]
    public IActionResult GetPriceInfo()
    {
        return Ok(new { currency = "eur" });
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/promotion-policy")]
    public IActionResult GetPromotionPolicy()
    {
        return Ok(new
        {
            enabled = true,
            minRadiusKm = 1,
            maxRadiusKm = 20015.1,
            defaultRadiusKm = 10,
            currency = "EUR"
        });
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/promotion-audience")]
    public IActionResult GetPromotionAudience([FromQuery] double radius = 10, [FromQuery] double? latitude = null, [FromQuery] double? longitude = null)
    {
        if (!double.IsFinite(radius) || radius < 1d || radius > 20015.1d)
            return BadRequest(new { error = "radius must be between 1 and 20015.1 km." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return Unauthorized();

        var recipients = _campaignNotificationsRepository.CountPromotionRecipients(contactId, radius);
        var density = recipients >= 500 ? "high" : recipients >= 100 ? "medium" : "low";
        return Ok(new
        {
            recipients,
            recipientCount = recipients,
            eligibleCustomers = recipients,
            radiusKm = radius,
            density,
            available = true
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    public async Task<IActionResult> BeginPayment([FromBody] BeginPaymentRequest paymentDetails, CancellationToken ct)
    {
        return await CreatePaymentIntent(paymentDetails, ct);
    }
}
