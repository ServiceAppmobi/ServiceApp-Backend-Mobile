using System.Net;
using System.Text;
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
    private readonly IConfiguration _configuration;
    private readonly IServiceRepository _serviceRepository;

    public PaymentController(
        IPaymentRepository paymentRepository,
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        IConfiguration configuration,
        IServiceRepository serviceRepository)
    {
        _paymentRepository = paymentRepository;
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _configuration = configuration;
        _serviceRepository = serviceRepository;
    }

    private async Task<string> GetStripeCustomerIdAsync(CancellationToken ct = default)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId)) return null;
        return await _accountRepository.AddUserToStripeAsync(contactId, ct);
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/create-payment-intent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] BeginPaymentRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var customerId = await GetStripeCustomerIdAsync(ct);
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

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/create-promotion-payment-intent")]
    public async Task<IActionResult> CreatePromotionPaymentIntent([FromBody] SendServicePromotionRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0 || !request.ServiceTypeId.HasValue || request.ServiceTypeId.Value == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var customerId = await GetStripeCustomerIdAsync(ct);
        var result = await _paymentRepository.CreatePromotionPaymentIntentAsync(customerId, providerContactId, request, ct);
        return Ok(result);
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Payment/webhook")]
    public async Task<IActionResult> StripeWebhook()
    {
        var webhookSecret = _configuration["AppSettings:StripeWebhookSecret"]
            ?? _configuration["Stripe:WebhookSecret"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripeWebhookSecret")
            ?? Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET");

        if (string.IsNullOrWhiteSpace(webhookSecret)
            || webhookSecret.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase)
            || webhookSecret.TrimStart().StartsWith("__", StringComparison.Ordinal))
        {
            return StatusCode((int)HttpStatusCode.ServiceUnavailable,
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
            // Signature verification must use the exact raw request body.
            stripeEvent = Stripe.EventUtility.ConstructEvent(payload, signature, webhookSecret, Stripe.EventUtility.DefaultTimeTolerance, false);
        }
        catch (Stripe.StripeException)
        {
            return BadRequest(new { error = "stripe_signature_invalid" });
        }
        catch (Exception)
        {
            return BadRequest(new { error = "stripe_payload_invalid" });
        }

        // Legacy behaviour sends ServicePromotion pushes only after a verified
        // payment_intent.succeeded event. The notification service recomputes
        // recipients from CRM and sends the original deep-link payload.
        if (string.Equals(stripeEvent.Type, "payment_intent.succeeded", StringComparison.Ordinal))
        {
            var metadataObject = JObject.Parse(payload)["data"]?["object"]?["metadata"] as JObject;
            var purpose = metadataObject?["purpose"]?.ToString();
            if (string.Equals(purpose, "service_promotion", StringComparison.Ordinal))
            {
                try
                {
                    var metadata = metadataObject.Properties().ToDictionary(p => p.Name, p => p.Value.ToString());
                    await _serviceRepository.SendServicePromotionNotificationsAsync(metadata, Culture, HttpContext.RequestAborted);
                }
                catch (Exception)
                {
                    // Stripe must retry if CRM targeting or FCM delivery could not be completed.
                    return StatusCode((int)HttpStatusCode.ServiceUnavailable,
                        new { error = "service_promotion_fulfilment_failed" });
                }
            }
        }

        // The legacy Payment webhook ignores all other event types.
        return Ok();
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
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-policy")]
    public IActionResult GetPromotionPolicy()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var price = _paymentRepository.GetPromotionPriceInfo(providerContactId);
        var serviceArea = _accountRepository.GetServiceArea(providerContactId);
        if (price == null || price.UnitAmountMinor <= 0)
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new { error = "promotion_price_not_configured" });
        return Ok(new
        {
            enabled = true,
            minRadiusKm = 1,
            maxRadiusKm = 100,
            defaultRadiusKm = serviceArea.RadiusKm ?? 10,
            minRecipients = 10,
            minimumTotalAmountMinor = price.UnitAmountMinor * 10,
            unitAmountMinor = price.UnitAmountMinor,
            currency = price.Currency,
            currencyDecimals = price.CurrencyDecimals,
            paymentRequired = true,
            paymentAvailable = true
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-quote")]
    public IActionResult GetPromotionQuote([FromBody] PromotionQuoteRequest request)
    {
        if (request == null || request.RecipientCount < 10 || request.RecipientCount > 1000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var price = _paymentRepository.GetPromotionPriceInfo(providerContactId);
        if (price == null || price.UnitAmountMinor <= 0)
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new { error = "promotion_price_not_configured" });
        var total = checked(price.UnitAmountMinor * request.RecipientCount);
        return Ok(new
        {
            recipientCount = request.RecipientCount,
            totalAmountMinor = total,
            amountMinor = total,
            minimumTotalAmountMinor = price.UnitAmountMinor * 10,
            unitAmountMinor = price.UnitAmountMinor,
            minRecipients = 10,
            currency = price.Currency,
            currencyDecimals = price.CurrencyDecimals,
            priceId = price.PriceId,
            paymentRequired = true,
            paymentAvailable = true
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-checkout")]
    public async Task<IActionResult> CreatePromotionCheckout([FromBody] PromotionCheckoutRequest request, CancellationToken ct)
    {
        if (request == null || request.ServiceId == Guid.Empty || request.RecipientCount < 10 ||
            request.RecipientCount > 1000 || string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var price = _paymentRepository.GetPromotionPriceInfo(providerContactId);
        if (price == null || price.UnitAmountMinor <= 0)
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new { error = "promotion_price_not_configured" });

        var expectedTotal = checked(price.UnitAmountMinor * request.RecipientCount);
        var expectedCurrency = price.Currency?.ToLowerInvariant();
        if (request.ExpectedTotalAmountMinor != expectedTotal ||
            !string.Equals(request.ExpectedCurrency, expectedCurrency, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(request.ExpectedPriceId, price.PriceId, StringComparison.Ordinal) ||
            !request.ExpectedPaymentRequired)
            return Conflict(new { error = "promotion_quote_conflict" });

        var serviceArea = _accountRepository.GetServiceArea(providerContactId);
        var availableRecipients = _serviceRepository.GetPromotionRecipients(providerContactId, serviceArea.RadiusKm ?? 10).Count;
        if (availableRecipients < request.RecipientCount)
            return BadRequest(new { error = "promotion_audience_too_small", recipientCount = availableRecipients });

        var customerId = await GetStripeCustomerIdAsync(ct);
        var intentResult = await _paymentRepository.CreatePromotionPaymentIntentAsync(customerId, providerContactId,
            new SendServicePromotionRequest
            {
                ServiceTypeId = request.ServiceId,
                RadiusKm = serviceArea.RadiusKm ?? 10,
                MaxRecipients = request.RecipientCount,
                Amount = expectedTotal,
                Currency = expectedCurrency
            }, ct, request.IdempotencyKey);

        var intent = JObject.FromObject(intentResult);
        var publishableKey = _configuration["AppSettings:StripePublishableKey"] ?? _configuration["Stripe:PublishableKey"];
        return Ok(new
        {
            campaignId = intent["id"]?.ToString(),
            clientSecret = intent["clientSecret"]?.ToString(),
            currency = intent["currency"]?.ToString()?.ToUpperInvariant(),
            totalAmountMinor = intent["amount"]?.Value<long>() ?? expectedTotal,
            paymentRequired = true,
            status = intent["status"]?.ToString(),
            publishableKey
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/PixPayment/PromotionPix")]
    public async Task<IActionResult> CreatePromotionPix([FromBody] PromotionPixRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.CampaignId) ||
            string.IsNullOrWhiteSpace(request.PayerName) || string.IsNullOrWhiteSpace(request.PayerEmail) ||
            !request.PayerEmail.Contains('@'))
            return BadRequest(new { status = "invalid", message = "Campaign, payer name and valid payer email are required." });

        var taxId = new string((request.TaxId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (taxId.Length != 11 && taxId.Length != 14)
            return BadRequest(new { status = "invalid", message = "A CPF (11 digits) or CNPJ (14 digits) tax id is required." });
        request.TaxId = taxId;

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var customerId = await GetStripeCustomerIdAsync(ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new { status = "error", message = "Stripe customer is not configured." });

        try
        {
            var result = await _paymentRepository.CreatePromotionPixPaymentIntentAsync(customerId, providerContactId, request, ct);
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { status = "invalid", message = ex.Message });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-campaign/{campaignId}/verify")]
    public async Task<IActionResult> VerifyPromotionCampaign([FromRoute] string campaignId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(campaignId)) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var intent = await _paymentRepository.GetPromotionPaymentIntentAsync(campaignId, ct);
        if (intent.Metadata == null || !intent.Metadata.TryGetValue("purpose", out var purpose) ||
            !string.Equals(purpose, "service_promotion", StringComparison.Ordinal) ||
            !intent.Metadata.TryGetValue("provider_id", out var ownerId) ||
            !string.Equals(ownerId, providerContactId.ToString(), StringComparison.Ordinal))
            return NotFound();
        if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            return Ok(new { campaignId, status = "succeeded", paymentRequired = true });

        var customerId = await GetStripeCustomerIdAsync(ct);
        var pixIntent = await _paymentRepository.FindSucceededPromotionPixPaymentIntentAsync(customerId, campaignId, ct);
        if (pixIntent != null)
            return Ok(new { campaignId, paymentIntentId = pixIntent.Id, status = "succeeded", paymentRequired = true });

        return StatusCode((int)HttpStatusCode.PaymentRequired,
            new { campaignId, status = intent.Status, paymentRequired = true });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-campaign/{campaignId}/cancel")]
    public async Task<IActionResult> CancelPromotionCampaign([FromRoute] string campaignId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(campaignId)) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var intent = await _paymentRepository.GetPromotionPaymentIntentAsync(campaignId, ct);
        if (intent.Metadata == null || !intent.Metadata.TryGetValue("purpose", out var purpose) ||
            !string.Equals(purpose, "service_promotion", StringComparison.Ordinal) ||
            !intent.Metadata.TryGetValue("provider_id", out var ownerId) ||
            !string.Equals(ownerId, providerContactId.ToString(), StringComparison.Ordinal))
            return NotFound();
        var customerId = await GetStripeCustomerIdAsync(ct);
        var paidPixIntent = await _paymentRepository.FindSucceededPromotionPixPaymentIntentAsync(customerId, campaignId, ct);
        if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) || paidPixIntent != null)
            return Conflict(new { error = "promotion_payment_already_succeeded" });
        if (string.Equals(intent.Status, "canceled", StringComparison.OrdinalIgnoreCase))
        {
            await _paymentRepository.CancelPromotionPixPaymentIntentAsync(customerId, campaignId, ct);
            return Ok(new { campaignId, status = "canceled" });
        }
        var canceled = await _paymentRepository.CancelPromotionPaymentIntentAsync(campaignId, ct);
        await _paymentRepository.CancelPromotionPixPaymentIntentAsync(customerId, campaignId, ct);
        return Ok(new { campaignId, status = canceled.Status });
    }

    [HttpGet]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-audience")]
    public IActionResult GetPromotionAudience()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var serviceArea = _accountRepository.GetServiceArea(providerContactId);
        var radius = serviceArea.RadiusKm.GetValueOrDefault(10);
        var profile = _accountRepository.GetUserData(providerContactId, Culture);
        var recipients = _serviceRepository.GetPromotionRecipients(providerContactId, radius);
        return Ok(new
        {
            recipientCount = recipients.Count,
            eligibleCustomers = recipients.Count,
            minRecipients = 10,
            latitude = profile.Lat,
            longitude = profile.Lng,
            radiusKm = radius,
            areaName = $"{radius:0.#} km",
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
