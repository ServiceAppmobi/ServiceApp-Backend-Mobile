using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize]
public class ServiceController : ApiControllerBase
{
    private readonly IServiceRepository _serviceRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly ICampaignNotificationsRepository _campaignNotificationsRepository;

    public ServiceController(IServiceRepository serviceRepository, IUserDetailsRepository userDetailsRepository, ICampaignNotificationsRepository campaignNotificationsRepository)
    {
        _serviceRepository = serviceRepository;
        _userDetailsRepository = userDetailsRepository;
        _campaignNotificationsRepository = campaignNotificationsRepository;
    }

    [HttpGet]
    public IActionResult Test() => Ok(new { status = "OK" });

    [HttpPost]
    public IActionResult RegisterServiceRequest([FromBody] RegisterServiceModel request)
    {
        if (request == null || request.ServiceTypeId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var orderId = _serviceRepository.RegisterServiceRequest(contactId, request);
        return Ok(new { orderId });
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
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        return Ok(_serviceRepository.GetServiceProviders(contactId, request ?? new GetCompaniesModel()));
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
        if (!double.IsFinite(radius) || radius < 1d || radius > 20015.1d)
            return BadRequest(new { error = "radius must be between 1 and 20015.1 km." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return Unauthorized();

        var recipientCount = _campaignNotificationsRepository.CountPromotionRecipients(contactId, radius);
        if (maxRecipients.HasValue) recipientCount = Math.Min(recipientCount, Math.Max(0, maxRecipients.Value));
        return Ok(new { radius, maxRecipients, recipients = recipientCount, recipientCount, available = true });
    }
}
