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
public class ServiceController : ApiControllerBase
{
    private readonly IServiceRepository _serviceRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly INotificationsRepository _notificationsRepository;
    private readonly IPushNotificationAdapter _pushNotifications;
    private readonly ILocalizationService _localization;

    public ServiceController(IServiceRepository serviceRepository, IUserDetailsRepository userDetailsRepository,
        INotificationsRepository notificationsRepository, IPushNotificationAdapter pushNotifications, ILocalizationService localization)
    {
        _serviceRepository = serviceRepository;
        _userDetailsRepository = userDetailsRepository;
        _notificationsRepository = notificationsRepository;
        _pushNotifications = pushNotifications;
        _localization = localization;
    }

    [HttpGet]
    public IActionResult Test() => Ok(new { status = "OK" });

    [HttpPost]
    public async Task<IActionResult> RegisterServiceRequest([FromBody] RegisterServiceModel request)
    {
        if (request == null || request.ServiceTypeId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var orderId = _serviceRepository.RegisterServiceRequest(contactId, request);
        var devices = _notificationsRepository.GetUserDeviceRegistrationsForServiceOrder(orderId);
        var message = _localization.GetString("PushProviderNewServiceRequestMessageText", Culture);
        var pushResult = await _pushNotifications.SendPushAsync(devices, message, PushActionType.ProviderServicePending, orderId.ToString(), HttpContext.RequestAborted);
        return Ok(new { Id = orderId, sendPushResult = pushResult, deviceRegistrations = devices });
    }

    [HttpPost]
    public IActionResult GetServiceRequest([FromBody] GetServiceModel request)
    {
        if (request == null || request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        return Ok(_serviceRepository.GetServiceRequest(request.OrderId));
    }

    [HttpPost]
    public IActionResult GetServiceProvider([FromBody] ServiceProviderInputModel request)
    {
        if (request == null || request.ProviderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        return Ok(_serviceRepository.GetServiceProvider(request.ProviderId));
    }

    [HttpPost]
    public IActionResult GetServiceProviderOpinions([FromBody] UserModel request)
    {
        if (request == null || request.UserId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        return Ok(_serviceRepository.GetServiceProviderOpinions(request.UserId));
    }

    [HttpPost]
    public IActionResult GetServiceProviders([FromBody] GetCompaniesModel request)
    {
        return Ok(_serviceRepository.GetServiceProviders(request ?? new GetCompaniesModel()));
    }

    [HttpGet]
    public IActionResult GetServicesGroups()
    {
        return Ok(_serviceRepository.GetServicesGroups(Culture));
    }

    [HttpGet]
    [HttpPost]
    public IActionResult GetServices([FromQuery] string serviceGroupId = null, [FromBody] TypeServiceModel request = null)
    {
        var rawId = !string.IsNullOrWhiteSpace(request?.ServiceGroupId) ? request.ServiceGroupId : serviceGroupId;
        Guid? groupId = Guid.TryParse(rawId, out var g) ? g : null;
        return Ok(_serviceRepository.GetServices(groupId, Culture));
    }

    [HttpGet]
    [Route("/GetPromotionRecipients")]
    public IActionResult GetPromotionRecipients([FromQuery] double radius = 10, [FromQuery] int? maxRecipients = null)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_serviceRepository.GetPromotionRecipients(contactId, radius, maxRecipients));
    }

    [HttpGet]
    [Route("/api/Service/GetOpenRequestsMap")]
    public IActionResult GetOpenRequestsMap([FromQuery] double latitude, [FromQuery] double longitude, [FromQuery] int radius = 2000)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
            Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        return Ok(_serviceRepository.GetNearbyProviderMapPins(latitude, longitude, radius));
    }


}
