using System.Globalization;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Localization;

namespace RoyalApps.Areas.API;

[ApiController]
[Multilanguage]
[Route("api/[controller]/[action]/{id?}")]
public abstract class ApiControllerBase : ControllerBase
{
    protected ILocalizationService Localization =>
        HttpContext.RequestServices.GetRequiredService<ILocalizationService>();

    protected CultureInfo Culture =>
        HttpContext.Items["Culture"] as CultureInfo
        ?? Localization.ResolveCulture(Request.Headers["culture"].FirstOrDefault());

    protected string UserId =>
        User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    protected string UserName =>
        User?.Identity?.Name ?? string.Empty;

    protected AuthorizationUser? TokenIsValid()
    {
        if (User?.Identity?.IsAuthenticated == true)
        {
            return new AuthorizationUser
            {
                userStatus = CommonConsts.OK,
                userName = UserName,
                userId = UserId
            };
        }

        return null;
    }

    protected IActionResult ErrorResponse(string errorCode, HttpStatusCode statusCode = HttpStatusCode.BadRequest)
    {
        return StatusCode((int)statusCode, new ErrorMessage
        {
            Code = errorCode,
            Message = Localization.GetErrorCode($"E{errorCode}", Culture)
        });
    }
}
