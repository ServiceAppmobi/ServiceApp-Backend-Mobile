using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;
using RoyalApps.Infrastructure.Notifications;
using RoyalApps.Infrastructure.Localization;
using RoyalApps.Areas.api.Models.NotificationsModel;

namespace RoyalApps.Areas.API;

[ApiAuthorize]
public class ClientController : ApiControllerBase
{
    private readonly IClientOrderRepository _clientRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly INotificationsRepository _notificationsRepository;
    private readonly IPushNotificationAdapter _pushNotifications;
    private readonly ILocalizationService _localization;

    public ClientController(IClientOrderRepository clientRepository, IUserDetailsRepository userDetailsRepository,
        INotificationsRepository notificationsRepository, IPushNotificationAdapter pushNotifications, ILocalizationService localization)
    {
        _clientRepository = clientRepository;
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
    public IActionResult GetAcceptedOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_clientRepository.GetOrdersByStatus(contactId.Value, 1));
    }

    [HttpGet]
    public IActionResult GetPendingOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_clientRepository.GetOrdersByStatus(contactId.Value, 1));
    }

    [HttpGet]
    public IActionResult GetCompletedOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_clientRepository.GetOrdersByStatus(contactId.Value, 100000000));
    }

    [HttpPost]
    public IActionResult SetDatesAndIssueDescription([FromBody] OrderRealizationDateRequest request)
    {
        if (request == null || request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.SetDatesAndIssueDescription(contactId.Value, request);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public async Task<IActionResult> SetOrderOpinion([FromBody] OrderOpinionRequest request)
    {
        if (request == null || request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.SetOrderOpinion(contactId.Value, request);
        if (!result.IsSuccess) return BadRequest(result.ErrorMessage);
        await NotifyProviderAsync(request.OrderId, PushActionType.ProviderServiceRating, "PushClientSetOrderOpinionMessageText");
        return NoContent();
    }

    [HttpPost]
    public async Task<IActionResult> CloseOrder([FromBody] CloseOrderRequest request)
    {
        if (request == null || request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.CloseOrder(contactId.Value, request.OrderId);
        if (!result.IsSuccess) return BadRequest(result.ErrorMessage);
        await NotifyProviderAsync(request.OrderId, PushActionType.ProviderServiceClosed, "PushClientCloseYourOrderMessageText");
        return NoContent();
    }

    [HttpPost]
    public IActionResult DeletePendingOrder([FromBody] DeleteOrderRequest request)
    {
        if (request == null || request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.DeletePendingOrder(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    private async Task NotifyProviderAsync(Guid orderId, PushActionType action, string messageKey)
    {
        var providerContactId = _clientRepository.GetOrderProviderContactId(orderId);
        if (!providerContactId.HasValue) return;
        var devices = _notificationsRepository.GetUserDeviceRegistrations(providerContactId.Value);
        var message = _localization.GetString(messageKey, Culture);
        await _pushNotifications.SendPushAsync(devices, message, action, orderId.ToString(), HttpContext.RequestAborted);
    }


}
