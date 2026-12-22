using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Auth;
using RoyalApps.Infrastructure.Identity;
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
    private readonly IRegisterRepository _registerRepository;
    private readonly IConfiguration _configuration;

    public AccountController(
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        ILegacyIdentityService identityService,
        IHomeAccountLookupRepository homeRepository,
        IOAuthTokenService tokenService,
        IAppleIdentityTokenValidator appleTokenValidator,
        IRegisterRepository registerRepository,
        IConfiguration configuration)
    {
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _identityService = identityService;
        _homeRepository = homeRepository;
        _tokenService = tokenService;
        _appleTokenValidator = appleTokenValidator;
        _registerRepository = registerRepository;
        _configuration = configuration;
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

        var userDetails = _userDetailsRepository.GetByLoginOrEmail(request.Login, request.Email);
        if (userDetails == null)
            return ErrorResponse(CommonConsts.E270, HttpStatusCode.BadRequest);
        if (string.IsNullOrWhiteSpace(userDetails.UserEmail))
            return ErrorResponse(CommonConsts.E271, HttpStatusCode.BadRequest);
        if (!Guid.TryParse(userDetails.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E272, HttpStatusCode.BadRequest);

        var user = await _identityService.FindByIdAsync(userDetails.UserId, ct);
        if (user == null || string.IsNullOrWhiteSpace(user.PasswordHash))
            return ErrorResponse(CommonConsts.E270, HttpStatusCode.BadRequest);

        var temporaryPassword = GenerateTemporaryPassword();
        var originalHash = user.PasswordHash;
        if (!await _identityService.SetPasswordAsync(user.Id, temporaryPassword, ct))
            return StatusCode((int)HttpStatusCode.InternalServerError);

        try
        {
            var smsResult = _accountRepository.SendPasswordResetSms(
                contactId, userDetails.UserName, userDetails.UserEmail, temporaryPassword, Culture);
            if (smsResult.IsSuccess)
                return NoContent();

            await _identityService.RestorePasswordHashAsync(user.Id, originalHash, CancellationToken.None);
            return BadRequest(smsResult.ErrorMessage);
        }
        catch
        {
            await _identityService.RestorePasswordHashAsync(user.Id, originalHash, CancellationToken.None);
            return StatusCode((int)HttpStatusCode.ServiceUnavailable,
                new { message = "Password reset SMS could not be queued. Please try again later." });
        }
    }

    private static string GenerateTemporaryPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@$%*-_";
        const string alphabet = upper + lower + digits + symbols;
        var characters = new List<char>
        {
            upper[RandomNumberGenerator.GetInt32(upper.Length)],
            lower[RandomNumberGenerator.GetInt32(lower.Length)],
            digits[RandomNumberGenerator.GetInt32(digits.Length)],
            symbols[RandomNumberGenerator.GetInt32(symbols.Length)]
        };
        while (characters.Count < 16)
            characters.Add(alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]);
        for (var i = characters.Count - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (characters[i], characters[j]) = (characters[j], characters[i]);
        }
        return new string(characters.ToArray());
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

        var emailVerified = principal?.FindFirst("email_verified")?.Value;
        if (string.Equals(emailVerified, "false", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { code = "608", message = "Apple did not verify the e-mail address." });

        var email = principal?.FindFirst("email")?.Value
            ?? principal?.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value;
        if (string.IsNullOrWhiteSpace(email))
            return BadRequest(new { code = "608", message = "Apple identity token does not contain an email claim." });

        var userDetails = _userDetailsRepository.GetByLoginOrEmail(null, email);
        if (userDetails == null || string.IsNullOrWhiteSpace(userDetails.UserName))
            return StatusCode((int)HttpStatusCode.InternalServerError,
                new { code = "500", message = "No ServiceApp account is linked to this Apple email. Registration is required." });

        var user = await _identityService.FindByNameAsync(userDetails.UserName, ct);
        if (user == null)
            return StatusCode((int)HttpStatusCode.InternalServerError,
                new { code = "500", message = "The ServiceApp account could not be loaded." });

        var accountModel = _homeRepository.GetUserCrmAccountType(user.UserName);
        return Ok(_tokenService.CreateToken(user.Id, user.UserName, accountModel.id));
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetUserDataByPhone([FromQuery] string phoneNumber, [FromQuery] string smsCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(phoneNumber) || string.IsNullOrWhiteSpace(smsCode))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (!_registerRepository.VerifySmsCode(phoneNumber, smsCode))
            return ErrorResponse(CommonConsts.E107, HttpStatusCode.BadRequest);

        var profile = _accountRepository.GetUserDataByPhone(phoneNumber);
        if (profile == null)
            return NotFound();

        // Preserve the legacy UserProfileWithToken response expected by Android PhoneActivateView.
        var userDetails = _userDetailsRepository.GetByLoginOrEmail(profile.Login, null);
        if (userDetails == null || string.IsNullOrWhiteSpace(userDetails.UserName))
            return StatusCode((int)HttpStatusCode.InternalServerError,
                new { message = "The registered account could not be resolved." });

        var user = await _identityService.FindByNameAsync(userDetails.UserName, ct);
        if (user == null)
            return StatusCode((int)HttpStatusCode.InternalServerError,
                new { message = "The registered account could not be loaded." });

        var accountModel = _homeRepository.GetUserCrmAccountType(user.UserName);
        var token = _tokenService.CreateToken(user.Id, user.UserName, accountModel.id);
        profile.AccessToken = token.AccessToken;
        profile.UserName = user.UserName;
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
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Account/service-area")]
    public IActionResult GetServiceArea()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_accountRepository.GetServiceArea(contactId));
    }

    [HttpPut]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Account/service-area")]
    public IActionResult UpdateServiceArea([FromBody] ServiceAreaUpdateRequest request)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _accountRepository.UpdateServiceArea(contactId, request);
        if (result == null || !result.IsSuccess)
            return BadRequest(result?.ErrorMessage ?? new ErrorMessage { Code = CommonConsts.E502, Message = "Service area could not be updated." });

        return Ok(_accountRepository.GetServiceArea(contactId));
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

        if (!string.IsNullOrWhiteSpace(userDetail.StripeCustomerId))
            return Ok(new { stripeCustomerId = userDetail.StripeCustomerId });

        var customerId = await _accountRepository.AddUserToStripeAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return ErrorResponse(CommonConsts.E556, HttpStatusCode.BadGateway);

        _userDetailsRepository.SetStripeCustomerId(UserId, customerId);
        return Ok(new { stripeCustomerId = customerId });
    }


    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Account/GetApartmentsList")]
    public IActionResult GetApartmentsList()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_accountRepository.GetUserApartmentsList(contactId));
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Account/GetHomeScreenData")]
    public IActionResult GetHomeScreenData([FromQuery] string apartmentId)
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        if (!Guid.TryParse(apartmentId, out var parsedApartmentId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        try
        {
            var dashboard = _accountRepository.GetHomeScreenData(contactId, parsedApartmentId);
            return dashboard == null ? NotFound() : Ok(dashboard);
        }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Account/GoogleLogin")]
    public async Task<IActionResult> GoogleLogin([FromBody] string userToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userToken)) return BadRequest();
        using var http = new HttpClient();
        var response = await http.GetAsync("https://oauth2.googleapis.com/tokeninfo?id_token=" + Uri.EscapeDataString(userToken.Trim()), ct);
        if (!response.IsSuccessStatusCode) return Unauthorized(new { code = "510", message = "Google token is invalid." });
        var info = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        var issuer = info?["iss"]?.GetValue<string>();
        var aud = info?["aud"]?.GetValue<string>();
        var audiences = (_configuration["Google:Audiences"] ?? _configuration["GoogleAudience"] ?? _configuration["GoogleAppId"] ?? "678055923177-jn1ttmiriookng3cm6jvfuqtj0goofrs.apps.googleusercontent.com")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if ((issuer != "accounts.google.com" && issuer != "https://accounts.google.com")
            || string.IsNullOrWhiteSpace(aud) || !audiences.Contains(aud, StringComparer.Ordinal)
            || !string.Equals(info?["email_verified"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            return Unauthorized(new { code = "510", message = "Google identity could not be verified for this application." });
        if (!long.TryParse(info?["exp"]?.ToString(), out var exp) || DateTimeOffset.FromUnixTimeSeconds(exp) <= DateTimeOffset.UtcNow)
            return Unauthorized(new { code = "510", message = "Google identity token has expired." });
        var email = info?["email"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(email)) return BadRequest(new { code = "608", message = "Verified email is missing." });
        return await CreateSocialLoginResponse(email, info?["given_name"]?.ToString(), info?["family_name"]?.ToString(),
            info?["picture"]?.ToString(), info?["locale"]?.ToString(), ct);
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Account/FacebookLogin")]
    public async Task<IActionResult> FacebookLogin([FromBody] string userToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userToken)) return BadRequest();
        var appId = _configuration["Facebook:AppId"] ?? _configuration["FacebookAppId"] ?? "2050484848492908";
        var appSecret = _configuration["Facebook:AppSecret"] ?? _configuration["FacebookSecret"];
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(appSecret))
            return StatusCode((int)HttpStatusCode.ServiceUnavailable, new { code = "610", message = "Facebook login is not configured on the server." });
        using var http = new HttpClient();
        var debugUrl = "https://graph.facebook.com/debug_token?input_token=" + Uri.EscapeDataString(userToken.Trim())
            + "&access_token=" + Uri.EscapeDataString(appId.Trim() + "|" + appSecret.Trim());
        var debugResponse = await http.GetAsync(debugUrl, ct);
        if (!debugResponse.IsSuccessStatusCode) return Unauthorized(new { code = "610", message = "Facebook token is invalid." });
        var debug = JsonNode.Parse(await debugResponse.Content.ReadAsStringAsync(ct))?["data"];
        if (debug?["is_valid"]?.GetValue<bool>() != true || !string.Equals(debug?["app_id"]?.ToString(), appId.Trim(), StringComparison.Ordinal))
            return Unauthorized(new { code = "610", message = "Facebook token was not issued for this application." });
        if (long.TryParse(debug?["expires_at"]?.ToString(), out var expiry) && expiry > 0
            && DateTimeOffset.FromUnixTimeSeconds(expiry) <= DateTimeOffset.UtcNow)
            return Unauthorized(new { code = "610", message = "Facebook token has expired." });
        var meResponse = await http.GetAsync("https://graph.facebook.com/me?fields=email,first_name,last_name,locale,picture.type(large)&access_token=" + Uri.EscapeDataString(userToken.Trim()), ct);
        if (!meResponse.IsSuccessStatusCode) return Unauthorized(new { code = "610", message = "Facebook profile could not be verified." });
        var me = JsonNode.Parse(await meResponse.Content.ReadAsStringAsync(ct));
        var email = me?["email"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(email)) return BadRequest(new { code = "608", message = "Facebook did not provide an email address." });
        return await CreateSocialLoginResponse(email, me?["first_name"]?.ToString(), me?["last_name"]?.ToString(),
            me?["picture"]?["data"]?["url"]?.ToString(), me?["locale"]?.ToString(), ct);
    }

    private async Task<IActionResult> CreateSocialLoginResponse(string email, string firstName, string lastName,
        string picture, string locale, CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByLoginOrEmail(null, email);
        if (details == null || string.IsNullOrWhiteSpace(details.UserName))
            return BadRequest(new { code = "214", message = "No ServiceApp account is linked to this email." });
        var user = await _identityService.FindByNameAsync(details.UserName, ct);
        if (user == null) return BadRequest(new { code = "214", message = "ServiceApp account could not be found." });
        var account = _homeRepository.GetUserCrmAccountType(user.UserName);
        var token = _tokenService.CreateToken(user.Id, user.UserName, account.id);
        return Ok(new SocialTokenResponseModel
        {
            AccessToken = token.AccessToken, TokenType = token.TokenType, ExpiresIn = token.ExpiresIn,
            UserName = token.UserName, AccountTypeId = token.AccountTypeId, Issued = token.Issued, Expires = token.Expires,
            Email = email, FirstName = firstName, LastName = lastName, ProfileImage = picture, Locale = locale
        });
    }

    [HttpGet]
    [ApiAuthorize]
    public IActionResult TokenTest()
    {
        return Ok(new { userId = UserId, userName = UserName });
    }
}
