using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Auth;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Infrastructure.Email;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

public class AccountController : ApiControllerBase
{
    private readonly IAccountRepository _accountRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly ILegacyIdentityService _identityService;
    private readonly IHomeAccountLookupRepository _homeRepository;
    private readonly IOAuthTokenService _tokenService;
    private readonly IAppleIdentityTokenValidator _appleTokenValidator;
    private readonly IEmailSender _emailSender;

    public AccountController(
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        ILegacyIdentityService identityService,
        IHomeAccountLookupRepository homeRepository,
        IOAuthTokenService tokenService,
        IAppleIdentityTokenValidator appleTokenValidator,
        IEmailSender emailSender)
    {
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _identityService = identityService;
        _homeRepository = homeRepository;
        _tokenService = tokenService;
        _appleTokenValidator = appleTokenValidator;
        _emailSender = emailSender;
    }

    [HttpGet]
    [AllowAnonymous]
    [Route("/api/Account/healthCheck")]
    public IActionResult HealthCheck()
    {
        return Ok(new { status = "OK", runtime = ".NET 10 Linux" });
    }

    [HttpGet]
    [ApiAuthorize]
    public IActionResult GetUserData()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var profile = _accountRepository.GetUserData(contactId, Culture);
        return Ok(profile);
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Account/PasswordReset")]
    public async Task<IActionResult> PasswordReset([FromBody] PasswordResetRequest request, CancellationToken ct)
    {
        if (request == null || (string.IsNullOrWhiteSpace(request.Login) && string.IsNullOrWhiteSpace(request.Email)))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var user = !string.IsNullOrWhiteSpace(request.Login)
            ? await _identityService.FindByNameAsync(request.Login.Trim(), ct)
            : await _identityService.FindByEmailAsync(request.Email.Trim(), ct);

        if (user == null || string.IsNullOrWhiteSpace(user.Email) || string.IsNullOrWhiteSpace(user.PasswordHash))
            return NoContent();

        if (!string.IsNullOrWhiteSpace(request.Email) &&
            !string.Equals(user.Email, request.Email.Trim(), StringComparison.OrdinalIgnoreCase))
            return NoContent();

        var temporaryPassword = GenerateTemporaryPassword();
        var originalHash = user.PasswordHash;
        if (!await _identityService.SetPasswordAsync(user.Id, temporaryPassword, ct))
            return StatusCode((int)HttpStatusCode.InternalServerError);

        try
        {
            await _emailSender.SendAsync(
                user.Email,
                "ServiceApp password reset",
                $"A password reset was requested for your ServiceApp account. Your temporary password is: {temporaryPassword}\n\nSign in and change this password immediately. If you did not request this change, contact ServiceApp support.",
                ct);
            return NoContent();
        }
        catch
        {
            var restored = await _identityService.RestorePasswordHashAsync(user.Id, originalHash, CancellationToken.None);
            if (!restored)
                return StatusCode((int)HttpStatusCode.InternalServerError,
                    new { message = "Password reset delivery failed and the previous password could not be restored. Contact support." });

            return StatusCode((int)HttpStatusCode.ServiceUnavailable,
                new { message = "Password reset email could not be sent. Please try again later." });
        }
    }

    private static string GenerateTemporaryPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@$%*-_";
        const string all = upper + lower + digits + symbols;
        var chars = new char[20];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];
        for (var i = 4; i < chars.Length; i++)
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];

        for (var i = chars.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Account/AppleLogin")]
    public async Task<IActionResult> AppleLogin([FromBody] string userToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userToken))
            return BadRequest(new { code = "608", message = "Apple identity token is missing." });

        System.Security.Claims.ClaimsPrincipal principal;
        try
        {
            principal = await _appleTokenValidator.ValidateAsync(userToken, ct);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new { code = "503", message = ex.Message });
        }
        catch
        {
            return Unauthorized(new { code = "401", message = "Apple identity token validation failed." });
        }

        var email = principal?.FindFirst("email")?.Value;
        if (string.IsNullOrWhiteSpace(email))
            return BadRequest(new { code = "608", message = "Apple identity token does not contain an email claim." });

        var user = await _identityService.FindByEmailAsync(email, ct);
        if (user == null)
            return StatusCode((int)HttpStatusCode.InternalServerError,
                new { code = "500", message = "No ServiceApp account is linked to this Apple email. Registration is required." });

        var accountModel = _homeRepository.GetUserCrmAccountType(user.UserName);
        return Ok(_tokenService.CreateToken(user.Id, user.UserName, accountModel.id));
    }

    [HttpGet]
    [AllowAnonymous]
    public IActionResult GetUserDataByPhone([FromQuery] string phoneNumber, [FromQuery] string smsCode)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var profile = _accountRepository.GetUserDataByPhone(phoneNumber);
        if (profile == null)
            return NotFound();

        return Ok(profile);
    }

    [HttpPost]
    [HttpPut]
    [ApiAuthorize]
    public IActionResult UpdateUserData([FromBody] UserProfileExtend userProfile)
    {
        if (userProfile == null)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _accountRepository.UpdateUserData(contactId, userProfile, Culture);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPut]
    [ApiAuthorize]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.OldPassword) || string.IsNullOrWhiteSpace(request.NewPassword))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var changed = await _identityService.ChangePasswordAsync(UserId, request.OldPassword, request.NewPassword, ct);
        return changed ? NoContent() : ErrorResponse(CommonConsts.E107, HttpStatusCode.BadRequest);
    }

    [HttpDelete]
    [ApiAuthorize]
    [Route("/api/Account/deleteContact")]
    public IActionResult DeleteContact()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _accountRepository.DeleteContact(contactId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Account/contacts/image/upload")]
    public IActionResult UploadUserPhoto([FromBody] UploadUserPhoto request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ImageBase64))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _accountRepository.UploadUserPhoto(contactId, request.ImageBase64);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpDelete]
    [ApiAuthorize]
    [Route("/api/Account/contacts/image/delete")]
    public IActionResult DeleteUserPhoto()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _accountRepository.DeleteUserPhoto(contactId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpGet]
    [ApiAuthorize]
    public IActionResult GetEmails()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        return Ok(_accountRepository.GetEmails(contactId));
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Account/contact/serviceEnabled")]
    public IActionResult GetServiceEnabled()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        return Ok(_accountRepository.GetServiceEnabled(contactId));
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Account/add")]
    public async Task<IActionResult> AddUserToStripe(CancellationToken ct)
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var customerId = await _accountRepository.AddUserToStripeAsync(contactId, ct);
        return Ok(new { stripeCustomerId = customerId });
    }

    [HttpGet]
    [ApiAuthorize]
    public IActionResult TokenTest()
    {
        return Ok(new { userId = UserId, userName = UserName });
    }
}
