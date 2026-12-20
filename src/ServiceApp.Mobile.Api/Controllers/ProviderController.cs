using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize(AccountType.ServiceProvider)]
public class ProviderController : ApiControllerBase
{
    private readonly IProviderOrderRepository _providerRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;

    public ProviderController(IProviderOrderRepository providerRepository, IUserDetailsRepository userDetailsRepository)
    {
        _providerRepository = providerRepository;
        _userDetailsRepository = userDetailsRepository;
    }

    private Guid? GetContactId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out var id) ? id : null;
    }

    [HttpGet]
    public IActionResult GetCompletedOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(contactId.Value, 100000000));
    }

    [HttpPost]
    public IActionResult GetCompletedOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetAcceptedOrderDetails(contactId.Value, request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public IActionResult AcceptOrder([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _providerRepository.AcceptOrder(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult MarkOrderAsPaid([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var result = _providerRepository.MarkOrderAsPaid(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult RejectOrder([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _providerRepository.RejectOrder(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpGet]
    public IActionResult GetPendingOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 1));
    }

    [HttpGet]
    public IActionResult GetAcceptedOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 1));
    }

    [HttpPost]
    public IActionResult GetAcceptedOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetAcceptedOrderDetails(contactId.Value, request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public IActionResult GetPendingOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null || request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetPendingOrderDetails(contactId.Value, request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpGet]
    public IActionResult GetOrderAcceptCost()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(new { cost = _providerRepository.GetOrderAcceptCost(contactId.Value) });
    }
}
