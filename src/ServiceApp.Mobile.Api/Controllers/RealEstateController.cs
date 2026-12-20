using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize]
public class RealEstateController : ApiControllerBase
{
    private readonly IRealEstateRepository _realEstateRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;

    public RealEstateController(IRealEstateRepository realEstateRepository, IUserDetailsRepository userDetailsRepository)
    {
        _realEstateRepository = realEstateRepository;
        _userDetailsRepository = userDetailsRepository;
    }

    [HttpPost]
    [HttpGet]
    public IActionResult GetRealEstates([FromBody] RealEstateRequest request = null)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        return Ok(_realEstateRepository.GetRealEstates(contactId));
    }
}
