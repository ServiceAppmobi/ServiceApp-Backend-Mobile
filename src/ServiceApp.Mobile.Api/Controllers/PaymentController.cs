using System.Net;
using System.Globalization;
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

    private async Task<string> GetStripeCustomerIdAsync(CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId) || contactId == Guid.Empty)
            return null;

        return await _accountRepository.AddUserToStripeAsync(contactId, ct);
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/create-payment-intent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] BeginPaymentRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        await StripeAccountGuard.ValidateAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), ct);
        var customerId = await GetStripeCustomerIdAsync(ct);
        if (string.IsNullOrWhiteSpace(customerId)) return Unauthorized();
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

        await StripeAccountGuard.ValidateAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), ct);
        var customer = await GetStripeCustomerIdAsync(ct);
        var intent = await _paymentRepository.GetPaymentIntentAsync(paymentIntentId, ct);
        // Generic/legacy confirmation cannot confirm somebody else's PaymentIntent
        // or bypass fulfillment-specific verification.
        if (string.IsNullOrWhiteSpace(customer) || intent.CustomerId != customer || intent.Metadata?.ContainsKey("purpose") == true)
            return Forbid();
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
            cfg["Stripe:PublishableKey"],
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

        await StripeAccountGuard.ValidateAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), ct);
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
        if (!double.IsFinite(request.RadiusKm) || request.RadiusKm < 1 || request.RadiusKm > 20015.1)
            return BadRequest(new { error = "RadiusKm must be between 1 and 20015.1." });
        if (request.MaxRecipients.HasValue && request.MaxRecipients.Value <= 0)
            return BadRequest(new { error = "MaxRecipients must be greater than zero." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return Unauthorized();

        await StripeAccountGuard.ValidateAsync(HttpContext.RequestServices.GetRequiredService<IConfiguration>(), ct);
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

        var amountMinor = checked(price.UnitAmountMinor * billableCount);
        var currency = price.Currency;
        if (price.UnitAmountMinor <= 0 || billableCount < Constants_PromoteMinRecipients ||
            (PromotionMinimumTotalMinor.TryGetValue(currency, out var minimum) && amountMinor < minimum))
            return BadRequest(new { error = "Promotion must meet the minimum recipient count and payment amount." });
        var key = GetStripePublishableKey();
        if (!(key.StartsWith("pk_live_") || key.StartsWith("pk_test_")))
            return StatusCode(503, new { error = "Stripe payment account key is not configured." });
        var customerId = await GetStripeCustomerIdAsync(ct);
        if (string.IsNullOrWhiteSpace(customerId)) return StatusCode(503, new { error = "Stripe customer is not configured." });
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        await using var checkoutGate = await PaymentOperationLock.AcquireAsync(cfg, "promotion-checkout:" + contactId.ToString("D"), ct);
        var seed = request.IdempotencyKey.GetValueOrDefault();
        var promotionId = seed == Guid.Empty ? Guid.NewGuid() : new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{contactId:D}:{seed:D}")).AsSpan(0,16));
        if ((request.ExpectedTotalAmountMinor.HasValue && request.ExpectedTotalAmountMinor != amountMinor)
            || (!string.IsNullOrWhiteSpace(request.ExpectedCurrency) && !string.Equals(request.ExpectedCurrency,currency,StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(request.ExpectedPriceId) && request.ExpectedPriceId != price.PriceId))
            return Conflict(new { error = "The promotion price or audience changed. Refresh the quote before paying." });
        var description = (request.Message ?? string.Empty).Trim();
        if (description.Length > 500) description = description[..500];

        var metadata = new Dictionary<string, string>
        {
            ["purpose"] = "service_promotion",
            ["price_id"] = price.PriceId,
            ["unit_amount_minor"] = price.UnitAmountMinor.ToString(CultureInfo.InvariantCulture),
            ["quote_currency"] = currency.ToLowerInvariant(),
            ["country_code"] = countryCode,
            ["promotion_id"] = promotionId.ToString("D"),
            ["provider_id"] = contactId.ToString("D"),
            ["service_id"] = request.ServiceTypeId.Value.ToString("D"),
            ["description"] = description,
            ["radius_km"] = request.RadiusKm.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["max_recipients"] = billableCount.ToString(CultureInfo.InvariantCulture)
        };

        Stripe.StripeException stripeError = null;
        Stripe.PaymentIntent intent = null;
        try
        {
            // Recover an unresolved campaign across process/app restarts instead
            // of allowing another payment for it. Stripe is the source of truth.
            var client = new Stripe.StripeClient(cfg["AppSettings:StripeSecretKey"] ?? cfg["Stripe:SecretKey"]);
            var unresolved = new List<Stripe.PaymentIntent>();
            await foreach (var existing in new Stripe.PaymentIntentService(client).ListAutoPagingAsync(new Stripe.PaymentIntentListOptions { Customer = customerId, Limit = 100 }, cancellationToken: ct))
            {
                var m = existing.Metadata;
                if (m?.GetValueOrDefault("purpose") == "service_promotion" && m.GetValueOrDefault("provider_id") == contactId.ToString("D") && existing.Status != "canceled" && string.IsNullOrWhiteSpace(m.GetValueOrDefault("promotion_dispatched_utc"))) unresolved.Add(existing);
            }
            if (unresolved.Count > 1) return Conflict(new { error = "Multiple unsettled promotion payments require reconciliation." });
            if (unresolved.Count == 1)
            {
                intent = unresolved[0];
                if (!Guid.TryParse(intent.Metadata.GetValueOrDefault("promotion_id"), out promotionId)) return Conflict(new { error = "Existing promotion payment requires reconciliation." });
                if (intent.Status != "succeeded" && (intent.Amount != amountMinor || !string.Equals(intent.Currency,currency,StringComparison.OrdinalIgnoreCase)
                    || intent.Metadata.GetValueOrDefault("service_id") != metadata["service_id"] || intent.Metadata.GetValueOrDefault("max_recipients") != metadata["max_recipients"]
                    || intent.Metadata.GetValueOrDefault("radius_km") != metadata["radius_km"] || intent.Metadata.GetValueOrDefault("description") != metadata["description"]))
                    return Conflict(new { error = "An earlier promotion is still payable. Cancel it or finish it before starting a new campaign.", promotionId, paymentIntentId = intent.Id });
            }
            else intent = await _paymentRepository.CreatePromotionPaymentIntentAsync(customerId, amountMinor, currency, "ServiceApp Promotion", metadata, ct);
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
            validUntil = intent.Created.AddDays(5),
            paymentRequired = intent.Status != "succeeded",
            customer = string.IsNullOrWhiteSpace(customerId)
                ? null
                : new { id = customerId, ephemeralKeySecret },
            publishableKey = GetStripePublishableKey()
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/cancel-promotion-payment")]
    public async Task<IActionResult> CancelPromotionPayment([FromBody] PromotionPaymentVerifyRequest request, CancellationToken ct)
    {
        if (request == null || !Guid.TryParse(request.PromotionId, out var promotionId) || string.IsNullOrWhiteSpace(request.PaymentIntentId)) return BadRequest();
        if (!Guid.TryParse(_userDetailsRepository.GetByUserId(UserId)?.UserIdCrm, out var contactId)) return Unauthorized();
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        await StripeAccountGuard.ValidateAsync(cfg, ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(cfg, "promotion:" + promotionId.ToString("D"), ct);
        var customer = await _accountRepository.AddUserToStripeAsync(contactId, ct);
        var service = new Stripe.PaymentIntentService(new Stripe.StripeClient(cfg["AppSettings:StripeSecretKey"] ?? cfg["Stripe:SecretKey"]));
        var intent = await service.GetAsync(request.PaymentIntentId, cancellationToken: ct);
        if (string.IsNullOrWhiteSpace(customer) || intent.CustomerId != customer || intent.Metadata?.GetValueOrDefault("purpose") != "service_promotion"
            || intent.Metadata.GetValueOrDefault("promotion_id") != promotionId.ToString("D") || intent.Metadata.GetValueOrDefault("provider_id") != contactId.ToString("D")) return Forbid();
        if (intent.Status == "succeeded") return Conflict(new { status = "payment_succeeded", canceled = false, paid = true });
        if (intent.Status != "canceled") intent = await service.CancelAsync(intent.Id, cancellationToken: ct);
        return Ok(new { status = intent.Status, canceled = intent.Status == "canceled", paid = false });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/verify-promotion-payment")]
    public async Task<IActionResult> VerifyPromotionPayment([FromBody] PromotionPaymentVerifyRequest request, CancellationToken ct)
    {
        if (request == null || !Guid.TryParse(request.PromotionId, out var promotionId) || string.IsNullOrWhiteSpace(request.PaymentIntentId))
            return BadRequest(new { error = "promotionId and paymentIntentId are required." });
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId)) return Unauthorized();
        return await FulfillPromotion(contactId, promotionId, request.PaymentIntentId, Culture, ct);
    }

    private async Task<IActionResult> FulfillPromotion(Guid contactId, Guid promotionId, string paymentIntentId, CultureInfo culture, CancellationToken ct)
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        await StripeAccountGuard.ValidateAsync(cfg, ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(cfg, "promotion:" + promotionId.ToString("D"), ct);
        var intent = await _paymentRepository.GetPaymentIntentAsync(paymentIntentId, ct);
        var metadata = intent.Metadata ?? new Dictionary<string, string>();
        var owner = await _accountRepository.AddUserToStripeAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(owner) || intent.CustomerId != owner || metadata.GetValueOrDefault("purpose") != "service_promotion"
            || metadata.GetValueOrDefault("promotion_id") != promotionId.ToString("D")
            || metadata.GetValueOrDefault("provider_id") != contactId.ToString("D"))
            return BadRequest(new { error = "Payment intent does not belong to this promotion and customer." });
        if (intent.Status != "succeeded") return Ok(new { paid = false, status = "payment_pending" });
        if (!Guid.TryParse(metadata.GetValueOrDefault("service_id"), out var serviceId)
            || !double.TryParse(metadata.GetValueOrDefault("radius_km"), NumberStyles.Float, CultureInfo.InvariantCulture, out var radius) || !double.IsFinite(radius) || radius < 1 || radius > 20015.1
            || !int.TryParse(metadata.GetValueOrDefault("max_recipients"), out var count) || count < 1 || count > 10000)
            return Conflict(new { paid = false, status = "invalid_quote" });
        long unit;
        string currency = metadata.GetValueOrDefault("quote_currency");
        if (!long.TryParse(metadata.GetValueOrDefault("unit_amount_minor"), NumberStyles.Integer, CultureInfo.InvariantCulture, out unit) || string.IsNullOrWhiteSpace(currency))
        {
            // Legacy intents created before quote metadata was added must still
            // match the current authoritative country Stripe price.
            var country = RoyalApps.Areas.api.Receptionist.ReceptionistStore.NormalizeCountry(_accountRepository.GetCountryCode(contactId));
            var legacy = await _paymentRepository.FindPromotionPriceAsync(country, ct);
            if (legacy == null) return Conflict(new { paid = false, status = "invalid_quote" });
            unit = legacy.UnitAmountMinor; currency = legacy.Currency;
        }
        if (unit <= 0 || unit > long.MaxValue / count || !AcceptancePayments.Captured(intent, unit * count, currency))
            return Conflict(new { paid = false, status = "amount_or_currency_mismatch" });

        if (!string.IsNullOrWhiteSpace(metadata.GetValueOrDefault("promotion_dispatched_utc")))
            return Ok(new { paid = true, status = "sent", notificationsSent = int.TryParse(metadata.GetValueOrDefault("promotion_push_accepted"), out var sent) ? sent : 0 });

        var result = await _campaignNotificationsRepository.DispatchPromotionAsync(contactId, serviceId,
            metadata.GetValueOrDefault("description") ?? string.Empty, radius, count, promotionId, culture, ct);
        if (result.TargetedContacts != count)
            return StatusCode(503, new { paid = true, status = "dispatching", notificationsSent = result.PushAccepted, targetedContacts = result.TargetedContacts, pushFailed = result.PushFailed });
        // Every target now has a durable CRM inbox record; APNs/FCM acceptance
        // is separately reported (it is not proof of device display).
        await _paymentRepository.UpdatePaymentIntentMetadataAsync(intent.Id, new Dictionary<string, string>
        {
            ["promotion_dispatched_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["promotion_campaign_id"] = result.CampaignId.ToString("D"),
            ["promotion_push_accepted"] = result.PushAccepted.ToString(CultureInfo.InvariantCulture),
            ["promotion_targeted_contacts"] = result.TargetedContacts.ToString(CultureInfo.InvariantCulture),
            ["promotion_push_failed"] = result.PushFailed.ToString(CultureInfo.InvariantCulture)
        }, ct);
        return Ok(new { paid = true, status = "sent", notificationsSent = result.PushAccepted, targetedContacts = result.TargetedContacts, pushFailed = result.PushFailed, campaignId = result.CampaignId.ToString("D") });
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Payment/webhook")]
    public async Task<IActionResult> StripeWebhook(CancellationToken ct)
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var secret = cfg["AppSettings:StripePaymentWebhookSecret"] ?? cfg["Stripe:PaymentWebhookSecret"]
            ?? cfg["AppSettings:StripeWebhookSecret"] ?? Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET");
        if (string.IsNullOrWhiteSpace(secret)) return StatusCode(503);
        string payload;
        using (var reader = new StreamReader(Request.Body)) payload = await reader.ReadToEndAsync(ct);
        JObject evt;
        try
        {
            Stripe.EventUtility.ConstructEvent(payload, Request.Headers["Stripe-Signature"].ToString(), secret, throwOnApiVersionMismatch: false);
            evt = JObject.Parse(payload);
        }
        catch { return BadRequest(new { error = "Invalid Stripe webhook signature or payload." }); }
        if ((string)evt["type"] != "payment_intent.succeeded") return Ok(new { received = true });
        var intentId = (string)evt["data"]?["object"]?["id"];
        if (string.IsNullOrWhiteSpace(intentId)) return BadRequest();
        // Retrieve current state from the configured ServiceApp Stripe account;
        // do not trust amounts or ownership in the webhook payload alone.
        await StripeAccountGuard.ValidateAsync(cfg, ct);
        var intent = await _paymentRepository.GetPaymentIntentAsync(intentId, ct);
        var data = intent.Metadata ?? new Dictionary<string,string>();
        if (data.GetValueOrDefault("purpose") == "service_request_acceptance")
        {
            if (!Guid.TryParse(data.GetValueOrDefault("provider_id"), out var provider) || !Guid.TryParse(data.GetValueOrDefault("order_id"), out var order)) return BadRequest();
            var acceptance = HttpContext.RequestServices.GetRequiredService<AcceptancePayments>();
            var result = await acceptance.Verify(provider, order, intent.Id, ct);
            return result.Accepted && result.Paid ? Ok(new { received = true }) : StatusCode(503);
        }
        if (data.GetValueOrDefault("purpose") == "service_promotion")
        {
            if (!Guid.TryParse(data.GetValueOrDefault("provider_id"), out var provider) || !Guid.TryParse(data.GetValueOrDefault("promotion_id"), out var promotion)) return BadRequest();
            return await FulfillPromotion(provider, promotion, intent.Id, CultureInfo.GetCultureInfo("en-US"), ct);
        }
        return Ok(new { received = true });
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/list-payment-methods")]
    public async Task<IActionResult> GetListPaymentMethods(CancellationToken ct)
    {
        var customerId = await GetStripeCustomerIdAsync(ct);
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

