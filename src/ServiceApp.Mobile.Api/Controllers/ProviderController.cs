using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;
using RoyalApps.Infrastructure.Notifications;
using RoyalApps.Infrastructure.Localization;
using RoyalApps.Areas.api.Models.NotificationsModel;

namespace RoyalApps.Areas.API;

[ApiAuthorize(AccountType.ServiceProvider)]
public class ProviderController : ApiControllerBase
{
    private readonly IProviderOrderRepository _providerRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly INotificationsRepository _notificationsRepository;
    private readonly IPushNotificationAdapter _pushNotifications;
    private readonly ILocalizationService _localization;
    private readonly IAccountRepository _accountRepository;

    public ProviderController(IProviderOrderRepository providerRepository, IUserDetailsRepository userDetailsRepository,
        INotificationsRepository notificationsRepository, IPushNotificationAdapter pushNotifications,
        ILocalizationService localization, IAccountRepository accountRepository)
    {
        _providerRepository = providerRepository;
        _userDetailsRepository = userDetailsRepository;
        _notificationsRepository = notificationsRepository;
        _pushNotifications = pushNotifications;
        _localization = localization;
        _accountRepository = accountRepository;
    }

    private Guid? GetContactId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out var id) ? id : null;
    }

    [HttpGet]
    public IActionResult GetCompletedOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(contactId.Value, 100000000));
    }

    [HttpPost]
    public IActionResult GetCompletedOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null || request.GetEffectiveOrderId() == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetAcceptedOrderDetails(contactId.Value, request.GetEffectiveOrderId());
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public async Task<IActionResult> AcceptOrder([FromBody] OrderRequestBase request)
    {
        if (request == null || request.GetEffectiveOrderId() == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var state = _providerRepository.GetAcceptanceState(contactId.Value, request.GetEffectiveOrderId());
        if (state.AlreadyAccepted) return Ok(new { paymentRequired = false, status = "accepted", accepted = true, paid = true, orderId = request.GetEffectiveOrderId() });
        var stateError = AcceptanceStateError(state, request.GetEffectiveOrderId());
        if (stateError != null) return stateError;
        if (state.PaymentRequired) return Conflict(new { paymentRequired = true, status = "checkout_required", accepted = false, paid = false, orderId = request.GetEffectiveOrderId() });
        return await CompleteAcceptanceAsync(contactId.Value, request.GetEffectiveOrderId(), false, false);
    }

    [HttpPost]
    public async Task<IActionResult> MarkOrderAsPaid([FromBody] OrderRequestBase request)
    {
        if (request == null || request.GetEffectiveOrderId() == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var result = _providerRepository.MarkOrderAsPaid(contactId.Value, request.GetEffectiveOrderId());
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult RejectOrder([FromBody] OrderRequestBase request)
    {
        if (request == null || request.GetEffectiveOrderId() == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var result = _providerRepository.RejectOrder(contactId.Value, request.GetEffectiveOrderId());
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpGet]
    public IActionResult GetPendingOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetPendingOrders(contactId.Value));
    }

    [HttpGet]
    public IActionResult GetAcceptedOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetAcceptedOrders(contactId.Value));
    }

    [HttpPost]
    public IActionResult GetAcceptedOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null || request.GetEffectiveOrderId() == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetAcceptedOrderDetails(contactId.Value, request.GetEffectiveOrderId());
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public IActionResult GetPendingOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null || request.GetEffectiveOrderId() == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetPendingOrderDetails(contactId.Value, request.GetEffectiveOrderId());
        return order == null ? NotFound() : Ok(order);
    }

    [HttpGet]
    public IActionResult GetOrderAcceptCost()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetOrderAcceptCost(contactId.Value));
    }

    [HttpPost]
    [Route("/api/Provider/AcceptanceCheckout")]
    public async Task<IActionResult> AcceptanceCheckout([FromBody] OrderRequestBase request, CancellationToken ct)
    {
        if (request == null || request.GetEffectiveOrderId() == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        try
        {
            var state = _providerRepository.GetAcceptanceState(contactId.Value, request.GetEffectiveOrderId());
            if (state.AlreadyAccepted) return Ok(new { paymentRequired = false, status = "accepted", accepted = true, paid = true, orderId = request.GetEffectiveOrderId() });
            var stateError = AcceptanceStateError(state, request.GetEffectiveOrderId());
            if (stateError != null) return stateError;
            if (!state.PaymentRequired) return await CompleteAcceptanceAsync(contactId.Value, request.GetEffectiveOrderId(), false, false);
            var customerId = await _accountRepository.AddUserToStripeAsync(contactId.Value, ct);
            if (string.IsNullOrWhiteSpace(customerId)) return StatusCode(502, AcceptanceError("error", "Could not create a Stripe customer for this account."));
            var paymentRepository = HttpContext.RequestServices.GetRequiredService<IPaymentRepository>();
            var payment = await paymentRepository.CreateAcceptanceCardPaymentIntentAsync(
                customerId, contactId.Value, request.GetEffectiveOrderId(), state.CountryName, ct);
            var ephemeralKeySecret = string.Empty;
            try
            {
                ephemeralKeySecret = await paymentRepository.CreateEphemeralKeyAsync(customerId, ct);
            }
            catch
            {
                // Legacy PaymentSheet continues with the PaymentIntent client secret when ephemeral-key creation fails.
            }
            return Ok(new
            {
                paymentRequired = true,
                status = "pending_payment",
                accepted = false,
                paid = false,
                orderId = request.GetEffectiveOrderId(),
                acceptanceId = payment.PaymentIntentId,
                paymentIntentId = payment.PaymentIntentId,
                clientSecret = payment.ClientSecret,
                publishableKey = GetStripePublishableKey(),
                currency = payment.Currency,
                totalAmountMinor = payment.AmountMinor,
                amountCents = payment.AmountMinor,
                amount = payment.AmountMinor,
                customerId,
                ephemeralKeySecret,
                customer = new { id = customerId, ephemeralKeySecret }
            });
        }
        catch (Exception ex) { return StatusCode(502, AcceptanceError("error", SafePaymentError(ex))); }
    }

    [HttpPost]
    [Route("/api/Provider/VerifyAcceptance")]
    public async Task<IActionResult> VerifyAcceptance([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var orderId = request?.EffectiveOrderId ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        try
        {
            var state = _providerRepository.GetAcceptanceState(contactId.Value, orderId);
            if (state.AlreadyAccepted) return Ok(new { paymentRequired = false, status = "accepted", accepted = true, paid = true, orderId });
            var stateError = AcceptanceStateError(state, orderId);
            if (stateError != null) return stateError;
            if (!state.PaymentRequired) return await CompleteAcceptanceAsync(contactId.Value, orderId, false, false);
            var customerId = await _accountRepository.AddUserToStripeAsync(contactId.Value, ct);
            var verify = await HttpContext.RequestServices.GetRequiredService<IPaymentRepository>()
                .VerifyAcceptancePaymentAsync(request.AcceptanceId, customerId, contactId.Value, orderId, state.CountryName, ct);
            if (verify?.Outcome == "paid") return await CompleteAcceptanceAsync(contactId.Value, orderId, true, false);
            if (verify?.Outcome == "pending") return StatusCode(402, new { paymentRequired = true, status = "pending", accepted = false, paid = false, orderId, message = verify.Message ?? "Payment not completed yet." });
            return BadRequest(AcceptanceError("invalid", verify?.Message ?? "The acceptance payment could not be verified."));
        }
        catch (Exception ex) { return StatusCode(502, AcceptanceError("error", SafePaymentError(ex))); }
    }

    [HttpPost]
    [Route("/api/Provider/CancelAcceptance")]
    public async Task<IActionResult> CancelAcceptance([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var orderId = request?.EffectiveOrderId ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        try
        {
            var state = _providerRepository.GetAcceptanceState(contactId.Value, orderId);
            if (state.AlreadyAccepted) return Ok(new { paymentRequired = false, status = "accepted", accepted = true, paid = true, orderId });
            var stateError = AcceptanceStateError(state, orderId);
            if (stateError != null) return stateError;
            var customerId = await _accountRepository.AddUserToStripeAsync(contactId.Value, ct);
            var result = await HttpContext.RequestServices.GetRequiredService<IPaymentRepository>()
                .CancelAcceptancePaymentAsync(request.AcceptanceId, customerId, contactId.Value, orderId, ct);
            if (result == null || !result.Success) return result?.Status == "not_found"
                ? NotFound(AcceptanceError("not_found", result.Message))
                : BadRequest(AcceptanceError(result?.Status ?? "error", result?.Message ?? "The acceptance payment could not be cancelled."));
            return Ok(new { status = result.Status, accepted = false, paid = result.Status == "succeeded", orderId });
        }
        catch (Exception ex) { return StatusCode(502, AcceptanceError("error", SafePaymentError(ex))); }
    }

    [HttpPost]
    [Route("/api/PixPayment/AcceptancePix")]
    public async Task<IActionResult> AcceptancePix([FromBody] AcceptancePixRequest request, CancellationToken ct)
    {
        var orderId = request?.EffectiveOrderId ?? Guid.Empty;
        var taxId = new string((request?.TaxId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (orderId == Guid.Empty || string.IsNullOrWhiteSpace(request?.PayerName) ||
            string.IsNullOrWhiteSpace(request.PayerEmail) || !request.PayerEmail.Contains("@") ||
            (taxId.Length != 11 && taxId.Length != 14))
            return BadRequest(AcceptanceError("invalid", "Payer name, a valid payer email and a CPF/CNPJ tax id are required."));
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        try
        {
            var state = _providerRepository.GetAcceptanceState(contactId.Value, orderId);
            if (state.AlreadyAccepted) return Ok(new { status = "paid", accepted = true, paid = true, pixCode = "", orderId });
            var stateError = AcceptanceStateError(state, orderId);
            if (stateError != null) return stateError;
            if (!state.PaymentRequired) return await CompleteAcceptanceAsync(contactId.Value, orderId, false, true);
            var customerId = await _accountRepository.AddUserToStripeAsync(contactId.Value, ct);
            var payment = await HttpContext.RequestServices.GetRequiredService<IPaymentRepository>()
                .CreateAcceptancePixPaymentIntentAsync(customerId, contactId.Value, orderId, state.CountryName, request, ct);
            return Ok(payment);
        }
        catch (Exception ex) { return StatusCode(502, AcceptanceError("error", SafePaymentError(ex))); }
    }

    private string GetStripePublishableKey()
    {
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        return cfg["AppSettings:Stripe_Publishable_Key"]
            ?? cfg["AppSettings:StripePublishableKey"]
            ?? cfg["Stripe_Publishable_Key"]
            ?? cfg["StripePublishableKey"]
            ?? Environment.GetEnvironmentVariable("STRIPE_PUBLISHABLE_KEY")
            ?? string.Empty;
    }

    private IActionResult AcceptanceStateError(AcceptanceOrderStateModel state, Guid orderId)
    {
        if (state == null || !state.Found || !state.BelongsToProvider)
            return NotFound(AcceptanceError("not_found", "Order not found for this provider."));
        if (state.IsUnavailable || state.IsInactive)
            return Conflict(AcceptanceError("unavailable", "This order is closed or no longer available."));
        return null;
    }

    private async Task<IActionResult> CompleteAcceptanceAsync(Guid contactId, Guid orderId, bool paid, bool pixResponse)
    {
        var result = _providerRepository.AcceptOrder(contactId, orderId);
        if (result.IsSuccess)
        {
            var notification = await NotifyClientAsync(orderId, PushActionType.ClientServiceAccepted, orderId.ToString());
            return Ok(new { paymentRequired = false, status = pixResponse ? "paid" : "accepted", accepted = true, paid = true, orderId,
                sendPushResult = notification.SendResult, deviceRegistrations = notification.Devices });
        }
        var state = _providerRepository.GetAcceptanceState(contactId, orderId);
        if (state.AlreadyAccepted)
            return Ok(new { paymentRequired = false, status = pixResponse ? "paid" : "accepted", accepted = true, paid = true, orderId });
        return Conflict(new { paymentRequired = !paid, status = "accept_failed", accepted = false, paid, orderId,
            message = result.ErrorMessage?.Message ?? "The order could not be accepted." });
    }

    private static object AcceptanceError(string status, string message) =>
        new { paymentRequired = true, status, accepted = false, paid = false, message };

    private static string SafePaymentError(Exception ex) =>
        ex is Stripe.StripeException && !string.IsNullOrWhiteSpace(ex.Message)
            ? ex.Message : "Could not process the acceptance payment. Please try again.";

    private async Task<(string SendResult, List<DeviceRegistration> Devices)> NotifyClientAsync(Guid orderId, PushActionType action, string identifier)
    {
        var clientContactId = _providerRepository.GetOrderClientContactId(orderId);
        if (!clientContactId.HasValue) return ("No client", new List<DeviceRegistration>());
        var devices = _notificationsRepository.GetUserDeviceRegistrations(clientContactId.Value);
        var message = _localization.GetString("PushProviderAcceptedYourServiceMessageText", Culture);
        var result = await _pushNotifications.SendPushAsync(devices, message, action, identifier, HttpContext.RequestAborted);
        return (result, devices);
    }



    [HttpGet]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/Arrival/Orders")]
    public IActionResult GetArrivalOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetArrivalOrders(contactId.Value));
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/Arrival/{orderId:guid}/Location")]
    public IActionResult UploadArrivalLocation([FromRoute] Guid orderId, [FromBody] ArrivalLocationRequest request)
    {
        if (request == null || orderId == Guid.Empty || !double.IsFinite(request.Latitude) ||
            !double.IsFinite(request.Longitude) || Math.Abs(request.Latitude) > 90 ||
            Math.Abs(request.Longitude) > 180 || request.Accuracy < 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        if (!_providerRepository.IsActiveAcceptedOrder(contactId.Value, orderId))
            return Ok(new { received = false, stop = true, status = "canceled" });

        // No provider-location CRM field/entity exists in the migrated schema yet.
        // Do not overwrite the customer's fixed service-address coordinates.
        return StatusCode((int)HttpStatusCode.ServiceUnavailable,
            new { error = "arrival_location_storage_not_configured" });
    }


}
