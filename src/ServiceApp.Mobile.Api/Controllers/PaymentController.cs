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

        var customerId = GetStripeCustomerId();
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
            stripeEvent = Stripe.EventUtility.ConstructEvent(payload, signature, webhookSecret);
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
            maxRadiusKm = 50,
            defaultRadiusKm = 10,
            currency = "EUR"
        });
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
