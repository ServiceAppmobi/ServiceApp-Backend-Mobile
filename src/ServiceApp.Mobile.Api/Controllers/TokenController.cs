using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Auth;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Repositories;

namespace RoyalApps.Controllers;

/// <summary>
/// Legacy OWIN-compatible OAuth2 /Token endpoint (grant_type=password).
/// Android and iOS apps POST application/x-www-form-urlencoded credentials here.
/// </summary>
[ApiController]
[AllowAnonymous]
public class TokenController : ControllerBase
{
    private readonly ILegacyIdentityService _identityService;
    private readonly IHomeAccountLookupRepository _homeRepository;
    private readonly IOAuthTokenService _tokenService;
    private readonly ILogger<TokenController> _logger;

    public TokenController(
        ILegacyIdentityService identityService,
        IHomeAccountLookupRepository homeRepository,
        IOAuthTokenService tokenService,
        ILogger<TokenController> logger)
    {
        _identityService = identityService;
        _homeRepository = homeRepository;
        _tokenService = tokenService;
        _logger = logger;
    }

    [HttpPost("/Token")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> IssueToken(
        [FromForm(Name = "grant_type")] string? grantType,
        [FromForm(Name = "username")] string? userName,
        [FromForm(Name = "password")] string? password,
        CancellationToken ct)
    {
        if (!string.Equals(grantType, "password", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new OAuthErrorModel
            {
                Error = "unsupported_grant_type",
                ErrorDescription = "Only grant_type=password is supported."
            });
        }

        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
        {
            return BadRequest(new OAuthErrorModel
            {
                Error = CommonConsts.E107,
                ErrorDescription = "The user name or password is incorrect."
            });
        }

        LegacyIdentityUser? user;
        try
        {
            user = await _identityService.FindAsync(userName, password, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Identity database lookup failed during /Token grant for {UserName}", userName);
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E109 });
        }

        if (user == null)
        {
            return BadRequest(new OAuthErrorModel
            {
                Error = CommonConsts.E107,
                ErrorDescription = "The user name or password is incorrect."
            });
        }

        try
        {
            var accountModel = _homeRepository.GetUserCrmAccountType(user.UserName);
            var tokenResponse = _tokenService.CreateToken(user.Id, user.UserName, accountModel.id);
            return Ok(tokenResponse);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CRM account type lookup failed during /Token grant for {UserName}", user.UserName);
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E110 });
        }
    }
}
