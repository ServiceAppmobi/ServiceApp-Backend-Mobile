using System.Net;
using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Newtonsoft.Json.Linq;
using RoyalApps.Infrastructure.Crm;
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
    private readonly IRealEstateRepository _realEstateRepository;
    private readonly IOAuthTokenService _tokenService;

    public AccountController(
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        ILegacyIdentityService identityService,
        IHomeAccountLookupRepository homeRepository,
        IRealEstateRepository realEstateRepository,
        IOAuthTokenService tokenService)
    {
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _identityService = identityService;
        _homeRepository = homeRepository;
        _realEstateRepository = realEstateRepository;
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
    [ApiAuthorize]
    [Route("/api/Account/GetApartmentsList")]
    public IActionResult GetApartmentsList()
    {
        var userDetail = _userDetailsRepository.GetByUserId(UserId);
        if (userDetail == null || !Guid.TryParse(userDetail.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        return Ok(_realEstateRepository.GetApartmentsList(contactId));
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
    [Route("/api/Account/service-area")]
    public IActionResult SetServiceArea([FromBody] JObject request, [FromServices] ICrmClientFactory crmFactory)
    {
        var user = _userDetailsRepository.GetByUserId(UserId);
        if (user == null || !Guid.TryParse(user.UserIdCrm, out var contactId))
            return Unauthorized();
        if (request == null) return BadRequest(new { message = "Service area is required." });
        var service = crmFactory.CreateOrganizationService();
        var query = new QueryExpression("account") { ColumnSet = new ColumnSet("accountid"), TopCount = 1 };
        query.Criteria.AddCondition("primarycontactid", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("businesstypecode", ConditionOperator.Equal, 100000001);
        var account = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        if (account == null) return NotFound(new { message = "Provider account not found." });
        var metadata = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
        {
            EntityLogicalName = "account", LogicalName = "new_obszardzialalnosci", RetrieveAsIfPublished = true
        });
        var options = ((EnumAttributeMetadata)metadata.AttributeMetadata).OptionSet.Options;
        var idText = request["companyBusinessAreaId"]?.ToString();
        int? optionId = null;
        if (int.TryParse(idText, out var id) && options.Any(o => o.Value == id)) optionId = id;
        else if (!string.IsNullOrWhiteSpace(idText)) return BadRequest(new { message = "Invalid service area." });
        else if (double.TryParse((request["radiusKm"] ?? request["distance"])?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var distance)
            && double.IsFinite(distance) && distance > 0)
        {
            foreach (var option in options)
            {
                foreach (var label in option.Label.LocalizedLabels)
                {
                    var match = System.Text.RegularExpressions.Regex.Match(label.Label ?? "",
                        @"^\s*([\d\s.,\u00A0\u202F]+)\s*km\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!match.Success) continue;
                    var number = System.Text.RegularExpressions.Regex.Replace(match.Groups[1].Value, @"\s", "");
                    if (System.Text.RegularExpressions.Regex.IsMatch(number, @"^\d{1,3}([.,]\d{3})+$"))
                        number = number.Replace(",", "").Replace(".", "");
                    else number = number.Replace(',', '.');
                    if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var km) && Math.Abs(km - distance) < 0.0001)
                    { optionId = option.Value; break; }
                }
                if (optionId.HasValue) break;
            }
        }
        if (!optionId.HasValue) return BadRequest(new { message = "Select a service area supported by your provider profile." });
        service.Update(new Entity("account", account.Id) { ["new_obszardzialalnosci"] = new OptionSetValue(optionId.Value) });
        return Ok(new { companyBusinessAreaId = optionId.Value.ToString(CultureInfo.InvariantCulture) });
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
