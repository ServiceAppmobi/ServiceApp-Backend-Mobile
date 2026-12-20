using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize]
public class CommunityController : ApiControllerBase
{
    private readonly ICommunityRepository _communityRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;

    public CommunityController(ICommunityRepository communityRepository, IUserDetailsRepository userDetailsRepository)
    {
        _communityRepository = communityRepository;
        _userDetailsRepository = userDetailsRepository;
    }

    private Guid? GetContactId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out var id) ? id : null;
    }

    [HttpGet]
    public IActionResult CheckIfCommunityMember()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(new { isMember = _communityRepository.CheckIfCommunityMember(contactId.Value) });
    }

    [HttpGet]
    public IActionResult GetContactDetails()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_communityRepository.GetContactDetails(contactId.Value));
    }

    [HttpGet]
    public IActionResult GetCommunityBoardMembers()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_communityRepository.GetCommunityBoardMembers(contactId.Value));
    }

    [HttpGet]
    public IActionResult GetAnnouncements()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_communityRepository.GetAnnouncements(contactId.Value));
    }

    [HttpGet]
    public IActionResult GetFailureReports()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_communityRepository.GetFailureReports(contactId.Value));
    }

    [HttpPost]
    public IActionResult RegisterFailureReport([FromBody] RegisterReport request)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _communityRepository.RegisterFailureReport(contactId.Value, request);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    [Route("/api/Community/advances/add")]
    public IActionResult AddAdvance([FromBody] AddAdvanceRequest request)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        return NoContent();
    }
}
