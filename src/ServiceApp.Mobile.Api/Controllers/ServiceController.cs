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
    private readonly IProviderOrderRepository _providerRepository;

    public ServiceController(IServiceRepository serviceRepository, IUserDetailsRepository userDetailsRepository, IProviderOrderRepository providerRepository)
    {
        _serviceRepository = serviceRepository;
        _userDetailsRepository = userDetailsRepository;
        _providerRepository = providerRepository;
    }

    [HttpGet]
    [ApiAuthorize(RoyalApps.Areas.api.Models.AccountModel.AccountType.ServiceProvider)]
    [Route("/api/Service/GetOpenRequestsMap")]
    public IActionResult GetOpenRequestsMap(
        [FromQuery] double? latitude,
        [FromQuery] double? longitude,
        [FromQuery] double? radius)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        // Calls with GPS + radius are the partner-geofence mode (radius in metres).
        // Calls without query parameters preserve the existing dynamic open-request map contract.
        if (latitude.HasValue || longitude.HasValue || radius.HasValue)
        {
            if (!latitude.HasValue || !longitude.HasValue || !radius.HasValue ||
                !double.IsFinite(latitude.Value) || !double.IsFinite(longitude.Value) ||
                Math.Abs(latitude.Value) > 90 || Math.Abs(longitude.Value) > 180 ||
                !double.IsFinite(radius.Value) || radius.Value < 50 || radius.Value > 20000)
                return BadRequest(new { status = "invalid_geofence_query" });

            return Ok(new
            {
                items = _providerRepository.GetActivePartnersMap(
                    contactId, latitude.Value, longitude.Value, radius.Value)
            });
        }

        return Ok(_providerRepository.GetOpenRequestsMap(contactId));
    }

    [HttpGet]
    public IActionResult Test() => Ok(new { status = "OK" });

    [HttpPost]
    public async Task<IActionResult> RegisterServiceRequest([FromBody] RegisterServiceModel request, CancellationToken ct)
    {
        if (request == null)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.ServiceTypeId == Guid.Empty && Guid.TryParse(request.serviceId, out var serviceId))
            request.ServiceTypeId = serviceId;
        if (request.ServiceTypeId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        request.Description ??= request.issueDescription;
        request.PlaceType ??= "100000001";
        request.Latitude ??= CrmValueHelpers.ParseCoordinate(request.lat);
        request.Longitude ??= CrmValueHelpers.ParseCoordinate(request.lng);
        request.ProviderIds = (request.ProviderIds ?? new List<Guid>())
            .Concat((request.serviceProviders ?? new List<string>())
                .Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty))
            .Where(x => x != Guid.Empty).Distinct().ToList();
        if (string.IsNullOrWhiteSpace(request.Address))
            request.Address = string.Join(", ", new[] {
                string.Join(" ", new[] { request.street, request.number }.Where(x => !string.IsNullOrWhiteSpace(x))),
                request.postalCode, request.city
            }.Where(x => !string.IsNullOrWhiteSpace(x)));

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        try
        {
            var orderId = await _serviceRepository.RegisterServiceRequestAsync(contactId, request, ct);
            return Ok(new { orderId });
        }
        catch (InvalidOperationException)
        {
            return ErrorResponse(CommonConsts.E235, HttpStatusCode.BadRequest);
        }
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
    public async Task<IActionResult> GetServiceProviders([FromBody] GetCompaniesModel request, CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        request ??= new GetCompaniesModel();
        if (!request.ServiceTypeId.HasValue && Guid.TryParse(request.serviceId, out var serviceId))
            request.ServiceTypeId = serviceId;
        request.Latitude ??= CrmValueHelpers.ParseCoordinate(request.lat);
        request.Longitude ??= CrmValueHelpers.ParseCoordinate(request.lng);
        try
        {
            return Ok(await _serviceRepository.GetServiceProvidersAsync(contactId, request, ct));
        }
        catch (InvalidOperationException)
        {
            return ErrorResponse(CommonConsts.E235, HttpStatusCode.BadRequest);
        }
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
        if (!double.IsFinite(radius) || radius < 0 || radius > 1000 || maxRecipients is < 1 or > 5000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        return Ok(_serviceRepository.GetPromotionRecipients(contactId, radius, maxRecipients));
    }
}
