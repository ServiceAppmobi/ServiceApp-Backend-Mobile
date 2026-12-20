using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

public class NotificationsController : ApiControllerBase
{
    private readonly INotificationsRepository _notificationsRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;

    public NotificationsController(
        INotificationsRepository notificationsRepository,
        IUserDetailsRepository userDetailsRepository)
    {
        _notificationsRepository = notificationsRepository;
        _userDetailsRepository = userDetailsRepository;
    }

    [HttpPost]
    [ApiAuthorize]
    public IActionResult RegisterOrUpdateDevice([FromBody] DeviceRegistration request)
    {
        var error = DeviceRegistration.IsValid(request);
        if (!string.IsNullOrWhiteSpace(error))
        {
            return BadRequest(new ErrorMessage
            {
                Code = error,
                Message = Localization.GetErrorCode($"E{error}", Culture)
            });
        }

        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
        {
            return ErrorResponse("501", HttpStatusCode.Unauthorized);
        }

        var result = _notificationsRepository.RegisterOrUpdateDevice(request, contactId, Culture);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    [ApiAuthorize]
    public IActionResult DeleteDevice([FromBody] DeviceRegistrationBase request)
    {
        var error = DeviceRegistrationBase.IsValid(request);
        if (!string.IsNullOrWhiteSpace(error))
        {
            return BadRequest(new ErrorMessage
            {
                Code = error,
                Message = Localization.GetErrorCode($"E{error}", Culture)
            });
        }

        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
        {
            return ErrorResponse("501", HttpStatusCode.Unauthorized);
        }

        var result = _notificationsRepository.DeleteDevice(request.DeviceId, contactId, Culture);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }
}
