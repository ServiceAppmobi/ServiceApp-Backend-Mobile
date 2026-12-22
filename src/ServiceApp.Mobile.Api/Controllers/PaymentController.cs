using System.Net;
using Stripe;
using Microsoft.Extensions.Configuration;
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
    private readonly IServiceRepository _serviceRepository;
    private readonly IProviderOrderRepository _providerRepository;
    private readonly IConfiguration _configuration;

    public PaymentController(
        IPaymentRepository paymentRepository,
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        IServiceRepository serviceRepository,
        IProviderOrderRepository providerRepository,
        IConfiguration configuration)
    {
        _paymentRepository = paymentRepository;
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _serviceRepository = serviceRepository;
        _providerRepository = providerRepository;
        _configuration = configuration;
    }

    private bool TryGetProviderContact(out Guid contactId)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out contactId) && contactId != Guid.Empty;
    }

    private async Task<string> EnsureStripeCustomerAsync(Guid contactId, CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (!string.IsNullOrWhiteSpace(details?.StripeCustomerId))
            return details.StripeCustomerId;

        var customerId = await _accountRepository.AddUserToStripeAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return null;

        _userDetailsRepository.SetStripeCustomerId(UserId, customerId);
        return customerId;
    }

    private IActionResult AcceptanceStateError(AcceptanceOrderState state, Guid orderId)
    {
        if (state == null || !state.Found || !state.BelongsToProvider)
            return NotFound(new { status = "not_found", accepted = false, paid = false, orderId, message = "Order not found for this provider." });
        if (state.IsUnavailable || state.IsInactive)
            return Conflict(new { status = "unavailable", accepted = false, paid = false, orderId, message = "This order is no longer available for this provider." });
        return null;
    }

    private object AcceptedResponse(Guid orderId, bool pix = false) => new
    {
        paymentRequired = false,
        status = pix ? "paid" : "accepted",
        accepted = true,
        paid = true,
        orderId
    };

    private IActionResult AcceptAfterVerifiedPayment(Guid providerId, Guid orderId, bool pix = false)
    {
        var accepted = _providerRepository.AcceptOrder(providerId, orderId);
        if (accepted == null || !accepted.IsSuccess)
        {
            var state = _providerRepository.GetAcceptanceState(providerId, orderId);
            if (state?.AlreadyAccepted == true)
                return Ok(AcceptedResponse(orderId, pix));
            return Conflict(new { status = "accept_failed", accepted = false, paid = false, orderId, message = accepted?.ErrorMessage?.Message ?? "The order could not be accepted." });
        }

        // AcceptOrder records the provider's acceptance/payment-start state.
        // MarkOrderAsPaid is called only after Stripe verification succeeded.
        var paid = _providerRepository.MarkOrderAsPaid(providerId, orderId);
        if (paid == null || !paid.IsSuccess)
            return Conflict(new { status = "accept_failed", accepted = false, paid = false, orderId, message = paid?.ErrorMessage?.Message ?? "The order payment could not be completed." });

        return Ok(AcceptedResponse(orderId, pix));
    }

    private string AcceptanceExceptionMessage(Exception ex) =>
        ex is StripeException && !string.IsNullOrWhiteSpace(ex.Message)
            ? ex.Message
            : "Could not process the acceptance payment. Please try again.";

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/create-payment-intent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] BeginPaymentRequest request, CancellationToken ct)
    {
        if (request?.OrderId == null || request.OrderId == Guid.Empty || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var orderId = request.OrderId.Value;
        var state = _providerRepository.GetAcceptanceState(providerId, orderId);
        if (state.AlreadyAccepted)
            return Ok(AcceptedResponse(orderId));
        var stateError = AcceptanceStateError(state, orderId);
        if (stateError != null)
            return stateError;

        if (!state.PaymentRequired)
            return AcceptAfterVerifiedPayment(providerId, orderId);

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = "Could not create a Stripe customer for this account." });

        var intent = await _paymentRepository.CreateAcceptancePaymentIntentAsync(customerId, providerId, orderId, state.CountryName, ct);
        string ephemeralKey = string.Empty;
        try { ephemeralKey = await _paymentRepository.CreateEphemeralKeyAsync(customerId, ct); }
        catch (StripeException) { }

        return Ok(new
        {
            paymentRequired = true,
            status = "pending_payment",
            accepted = false,
            paid = false,
            orderId,
            acceptanceId = intent.Id,
            paymentIntentId = intent.Id,
            clientSecret = intent.ClientSecret,
            publishableKey = _configuration["AppSettings:StripePublishableKey"] ?? _configuration["Stripe:PublishableKey"],
            currency = (intent.Currency ?? string.Empty).ToUpperInvariant(),
            totalAmountMinor = intent.Amount,
            amountCents = intent.Amount,
            amount = intent.Amount,
            customerId,
            ephemeralKey,
            ephemeralKeySecret = ephemeralKey,
            customer = new { id = customerId, ephemeralKeySecret = ephemeralKey }
        });
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/use-payment-intent/{paymentIntentId}")]
    public async Task<IActionResult> UsePaymentIntent([FromRoute] string paymentIntentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        if (!TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var profile = _accountRepository.GetUserData(providerId, Culture);
        if (profile == null || string.IsNullOrWhiteSpace(profile.Country))
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);
        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "Could not create a Stripe customer for this account." });

        var result = await _paymentRepository.CreateAndConfirmPaymentIntentAsync(customerId, providerId, profile.Country, paymentIntentId, ct);
        return Ok(result);
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/create-promotion-payment-intent")]
    public async Task<IActionResult> CreatePromotionPaymentIntent([FromBody] SendServicePromotionRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        // Promotion checkout must use the server-configured promotion price.
        // The mobile client must not be able to choose the charge amount.
        return StatusCode(StatusCodes.Status501NotImplemented,
            new { message = "Promotion checkout is not yet connected to the verified promotion-price workflow." });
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
        if (!TryGetProviderContact(out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var customerId = await EnsureStripeCustomerAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return Ok(new { data = Array.Empty<object>() });

        var result = await _paymentRepository.ListPaymentMethodsAsync(customerId, ct);
        return Ok(new { data = result });
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/info-credit-card")]
    public async Task<IActionResult> GetPriceInfo(CancellationToken ct)
    {
        if (!TryGetProviderContact(out var contactId))
            return ErrorResponse(CommonConsts.E515, HttpStatusCode.Unauthorized);

        var profile = _accountRepository.GetUserData(contactId, Culture);
        if (profile == null || string.IsNullOrWhiteSpace(profile.Country))
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);

        var customerId = await EnsureStripeCustomerAsync(contactId, ct);
        var result = await _paymentRepository.GetPriceInfoAsync(profile.Country, customerId, ct);
        return result == null
            ? ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest)
            : Ok(result);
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
    [ApiAuthorize]
    [Route("/api/Payment/promotion-audience")]
    public IActionResult GetPromotionAudience([FromQuery] double radius = 10, [FromQuery] double? latitude = null, [FromQuery] double? longitude = null)
    {
        // Audience coordinates come from the authenticated provider's CRM profile,
        // matching the legacy GetPromotionRecipients behavior; caller-supplied
        // coordinates must not be used to select other customers.
        _ = latitude;
        _ = longitude;
        if (!double.IsFinite(radius) || radius < 0 || radius > 1000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var recipientCount = _serviceRepository.GetPromotionRecipients(contactId, radius).Count;
        return Ok(new
        {
            recipients = recipientCount,
            radiusKm = radius,
            available = recipientCount > 0
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    public async Task<IActionResult> BeginPayment([FromBody] BeginPaymentRequest paymentDetails, CancellationToken ct)
    {
        return await CreatePaymentIntent(paymentDetails, ct);
    }
}
