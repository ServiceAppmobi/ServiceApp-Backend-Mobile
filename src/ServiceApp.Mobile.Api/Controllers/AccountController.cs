using System.Net;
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

    public AccountController(
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        ILegacyIdentityService identityService,
        IHomeAccountLookupRepository homeRepository,
        IOAuthTokenService tokenService)
    {
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _identityService = identityService;
        _homeRepository = homeRepository;
        _tokenService = tokenService;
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

    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> Token([FromBody] TokenRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.UserName) || string.IsNullOrWhiteSpace(request.Password))
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E107, ErrorDescription = "The user name or password is incorrect." });

        var user = await _identityService.FindAsync(request.UserName, request.Password, ct);
        if (user == null)
            return BadRequest(new OAuthErrorModel { Error = CommonConsts.E107, ErrorDescription = "The user name or password is incorrect." });

        var accountModel = _homeRepository.GetUserCrmAccountType(user.UserName);
        var tokenResponse = _tokenService.CreateToken(user.Id, user.UserName, accountModel.id);
        return Ok(tokenResponse);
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

    [HttpGet]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Account/service-area")]
    public IActionResult GetServiceArea()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_accountRepository.GetServiceArea(contactId));
    }

    [HttpPut]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Account/service-area")]
    public IActionResult UpdateServiceArea([FromBody] ServiceAreaRequest request)
    {
        if (request == null)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var distance = request.RadiusKm ?? request.Distance;
        if (!distance.HasValue)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var result = _accountRepository.UpdateServiceArea(contactId, distance.Value);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }


}
