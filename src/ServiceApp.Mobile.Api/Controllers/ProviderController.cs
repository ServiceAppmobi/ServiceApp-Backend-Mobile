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

    private Guid? GetAccountId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out var id) ? id : null;
    }

    [HttpGet]
    public IActionResult GetCompletedOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 100000000));
    }

    [HttpPost]
    public IActionResult GetCompletedOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetAccountId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetProviderOrders(contactId.Value, 100000000, accepted: null)
            .FirstOrDefault(x => x.id == request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public IActionResult AcceptOrder([FromBody] OrderRequestBase request)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _providerRepository.AcceptOrder(accountId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult MarkOrderAsPaid([FromBody] OrderRequestBase request)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetAccountId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _providerRepository.MarkOrderAsPaid(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult RejectOrder([FromBody] OrderRequestBase request)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _providerRepository.RejectOrder(accountId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpGet]
    public IActionResult GetPendingOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 1, accepted: false));
    }

    [HttpGet]
    public IActionResult GetAcceptedOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 1, accepted: true));
    }

    [HttpPost]
    public IActionResult GetAcceptedOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetAccountId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetProviderOrders(contactId.Value, 1, accepted: true)
            .FirstOrDefault(x => x.id == request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public IActionResult GetPendingOrderDetails([FromBody] OrderRequestBase request)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetAccountId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var order = _providerRepository.GetProviderOrders(contactId.Value, 1, accepted: false)
            .FirstOrDefault(x => x.id == request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpGet]
    public IActionResult GetOrderAcceptCost()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetOrderAcceptCost(accountId.Value));
    }
}
