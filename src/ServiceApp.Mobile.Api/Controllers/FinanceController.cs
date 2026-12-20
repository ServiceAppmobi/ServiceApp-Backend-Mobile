using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize]
public class FinanceController : ApiControllerBase
{
    private readonly IFinanceRepository _financeRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;

    public FinanceController(IFinanceRepository financeRepository, IUserDetailsRepository userDetailsRepository)
    {
        _financeRepository = financeRepository;
        _userDetailsRepository = userDetailsRepository;
    }

    private Guid? GetContactId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out var id) ? id : null;
    }

    [HttpGet]
    public IActionResult GetFinances()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_financeRepository.GetFinances(contactId.Value));
    }

    [HttpGet]
    public IActionResult GetRentBalance()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_financeRepository.GetRentBalance(contactId.Value));
    }

    [HttpGet]
    public IActionResult GetRents()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_financeRepository.GetRents(contactId.Value, paidOnly: false));
    }

    [HttpGet]
    public IActionResult GetPaidRents()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_financeRepository.GetRents(contactId.Value, paidOnly: true));
    }
}
