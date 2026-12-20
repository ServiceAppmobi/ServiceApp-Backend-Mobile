using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;

namespace RoyalApps.Areas.API;

public class AuthenticationController : ApiControllerBase
{
    [HttpGet]
    [AllowAnonymous]
    public IActionResult IsTokenValid()
    {
        var authUser = TokenIsValid();
        if (authUser?.userStatus == CommonConsts.OK)
        {
            return NoContent();
        }

        return ErrorResponse(CommonConsts.E280, HttpStatusCode.BadRequest);
    }
}
