using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[AllowAnonymous]
public class RegisterController : ApiControllerBase
{
    private readonly IRegisterRepository _registerRepository;

    public RegisterController(IRegisterRepository registerRepository)
    {
        _registerRepository = registerRepository;
    }

    [HttpPost]
    public async Task<IActionResult> RegisterCustomerInSql([FromBody] RegisterModel request, CancellationToken ct)
    {
        var result = await _registerRepository.RegisterCustomerAsync(request, Culture, ct);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public async Task<IActionResult> RegisterCustomer([FromBody] RegisterModel request, CancellationToken ct)
    {
        var result = await _registerRepository.RegisterCustomerAsync(request, Culture, ct);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public async Task<IActionResult> RegisterServiceProvider([FromBody] RegisterServiceProviderModel request, CancellationToken ct)
    {
        var result = await _registerRepository.RegisterServiceProviderAsync(request, Culture, ct);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult AccountVerification([FromBody] SMSVerification request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.phone))
        {
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        }

        var code = RandomNumberGenerator.GetInt32(1000, 9999).ToString();
        var result = _registerRepository.SaveSmsVerificationCode(request.phone, code, Culture);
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
