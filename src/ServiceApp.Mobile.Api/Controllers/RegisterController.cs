using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Infrastructure.Auth;

namespace RoyalApps.Areas.API;

[AllowAnonymous]
public class RegisterController : ApiControllerBase
{
    private readonly IRegisterRepository _registerRepository;
    private readonly ILegacyIdentityService _identityService;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly IHomeAccountLookupRepository _homeRepository;
    private readonly IOAuthTokenService _tokenService;

    public RegisterController(
        IRegisterRepository registerRepository,
        ILegacyIdentityService identityService,
        IUserDetailsRepository userDetailsRepository,
        IHomeAccountLookupRepository homeRepository,
        IOAuthTokenService tokenService)
    {
        _registerRepository = registerRepository;
        _identityService = identityService;
        _userDetailsRepository = userDetailsRepository;
        _homeRepository = homeRepository;
        _tokenService = tokenService;
    }

    private async Task<IActionResult> IssueRegistrationToken(string login, CancellationToken ct)
    {
        var user = await _identityService.FindByNameAsync(login, ct);
        if (user == null) return StatusCode(500, new { message = "Registration completed but the account could not be loaded." });
        var details = _userDetailsRepository.GetByUserId(user.Id);
        if (details == null) return StatusCode(500, new { message = "Registration completed but the CRM account mapping is missing." });
        var account = _homeRepository.GetUserCrmAccountType(user.UserName);
        return Ok(_tokenService.CreateToken(user.Id, user.UserName, account.id));
    }

    [HttpPost]
    public async Task<IActionResult> RegisterCustomerInSql([FromBody] RegisterModel request, CancellationToken ct)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var result = await _registerRepository.RegisterCustomerAsync(request, Culture, ct);
        return result.IsSuccess ? await IssueRegistrationToken(request.login, ct) : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public async Task<IActionResult> RegisterCustomer([FromBody] RegisterModel request, CancellationToken ct)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var result = await _registerRepository.RegisterCustomerAsync(request, Culture, ct);
        return result.IsSuccess ? await IssueRegistrationToken(request.login, ct) : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public async Task<IActionResult> RegisterServiceProvider([FromBody] RegisterServiceProviderModel request, CancellationToken ct)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var result = await _registerRepository.RegisterServiceProviderAsync(request, Culture, ct);
        return result.IsSuccess ? await IssueRegistrationToken(request.login, ct) : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public async Task<IActionResult> AccountVerification([FromBody] SMSVerification request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.phone))
        {
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        }

        var code = RandomNumberGenerator.GetInt32(1000, 9999).ToString();
        var result = await _registerRepository.SaveSmsVerificationCodeAsync(request.phone, code, Culture, ct);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult CheckVerificationCode([FromBody] SmsCodeVerification request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.phone) || string.IsNullOrWhiteSpace(request.code))
        {
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        }

        var valid = _registerRepository.VerifySmsCode(request.phone, request.code);
        return valid ? NoContent() : ErrorResponse(CommonConsts.E107, HttpStatusCode.BadRequest);
    }

    [HttpPost]
    [ApiAuthorize]
    public IActionResult RequestContacts([FromBody] RequestContactModel request)
    {
        var registered = _registerRepository.FindRegisteredContacts(request?.phoneNumbers ?? new List<string>());
        return Ok(registered);
    }

    [HttpPost]
    public IActionResult GetLoginExists([FromBody] RegisterModel request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.login))
        {
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        }

        var exists = _registerRepository.LoginExists(request.login);
        return Ok(new { exists });
    }
}
