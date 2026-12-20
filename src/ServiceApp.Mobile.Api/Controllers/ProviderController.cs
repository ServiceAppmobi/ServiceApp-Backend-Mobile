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

    public ProviderController(IProviderOrderRepository providerRepository, IUserDetailsRepository userDetailsRepository,
        INotificationsRepository notificationsRepository, IPushNotificationAdapter pushNotifications, ILocalizationService localization)
    {
        _providerRepository = providerRepository;
        _userDetailsRepository = userDetailsRepository;
        _notificationsRepository = notificationsRepository;
        _pushNotifications = pushNotifications;
        _localization = localization;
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
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetAcceptedOrderDetails(contactId.Value, request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public async Task<IActionResult> AcceptOrder([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var result = _providerRepository.AcceptOrder(contactId.Value, request.OrderId);
        if (!result.IsSuccess) return BadRequest(result.ErrorMessage);
        var notification = await NotifyClientAsync(request.OrderId, PushActionType.ClientServiceAccepted, request.OrderId.ToString());
        return Ok(new { sendPushResult = notification.SendResult, deviceRegistrations = notification.Devices });
    }

    [HttpPost]
    public async Task<IActionResult> MarkOrderAsPaid([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var result = _providerRepository.MarkOrderAsPaid(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult RejectOrder([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var result = _providerRepository.RejectOrder(contactId.Value, request.OrderId);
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
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetAcceptedOrderDetails(contactId.Value, request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public IActionResult GetPendingOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetPendingOrderDetails(contactId.Value, request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpGet]
    public IActionResult GetOrderAcceptCost()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetOrderAcceptCost(contactId.Value));
    }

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
