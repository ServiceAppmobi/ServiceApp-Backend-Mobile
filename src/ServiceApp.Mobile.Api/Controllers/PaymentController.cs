using System.Net;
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

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/create-promotion-payment-intent")]
    public async Task<IActionResult> CreatePromotionPaymentIntent([FromBody] SendServicePromotionRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var customerId = GetStripeCustomerId();
        var result = await _paymentRepository.CreatePaymentIntentAsync(customerId, new BeginPaymentRequest
        {
            Amount = request.Amount,
            Currency = request.Currency,
            Description = "ServiceApp Promotion"
        }, ct);
        return Ok(result);
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Payment/webhook")]
    public IActionResult StripeWebhook()
    {
        return Ok(new { received = true });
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
