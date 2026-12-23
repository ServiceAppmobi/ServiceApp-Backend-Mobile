using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.API.Models;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Infrastructure.Auth;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Repositories;

namespace RoyalApps.Controllers;

[ApiController]
[AllowAnonymous]
public class TokenController : ControllerBase
{
    private readonly ILegacyIdentityService _identityService;
    private readonly IHomeAccountLookupRepository _homeRepository;
    private readonly IOAuthTokenService _tokenService;
    private readonly ILogger<TokenController> _logger;

    public TokenController(ILegacyIdentityService identityService, IHomeAccountLookupRepository homeRepository, IOAuthTokenService tokenService, ILogger<TokenController> logger)
    {
        _identityService = identityService;
        _homeRepository = homeRepository;
        _tokenService = tokenService;
        _logger = logger;
    }

    [HttpPost("/Token")]
    [HttpPost("/api/Account/Token")]
    public async Task<IActionResult> IssueToken(CancellationToken ct)
    {
        string? grantType = "password";
        string? userName;
        string? password;

        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            grantType = form["grant_type"].FirstOrDefault();
            userName = form["username"].FirstOrDefault() ?? form["userName"].FirstOrDefault() ?? form["email"].FirstOrDefault();
            password = form["password"].FirstOrDefault();
        }
        else if (Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            var request = await JsonSerializer.DeserializeAsync<TokenRequest>(Request.Body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true }, ct);
            userName = request?.UserName;
            password = request?.Password;
        }
        else
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        if (!string.Equals(grantType, "password", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new OAuthErrorModel { Error = "unsupported_grant_type", ErrorDescription = "Only grant_type=password is supported." });

        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E107, ErrorDescription = "The user name or password is incorrect." });

        LegacyIdentityUser? user;
        try
        {
            user = await _identityService.FindAsync(userName, password, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Identity database lookup failed during mobile token grant for {UserName}", userName);
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E109 });
        }

        if (user == null)
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E107, ErrorDescription = "The user name or password is incorrect." });

        try
        {
            var accountModel = _homeRepository.GetUserCrmAccountType(user.UserName);
            return Ok(_tokenService.CreateToken(user.Id, user.UserName, accountModel.id));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CRM account type lookup failed during mobile token grant for {UserName}", user.UserName);
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E110 });
        }
    }
}
