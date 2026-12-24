using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize]
public class ClientController : ApiControllerBase
{
    private readonly IClientOrderRepository _clientRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;

    public ClientController(IClientOrderRepository clientRepository, IUserDetailsRepository userDetailsRepository)
    {
        _clientRepository = clientRepository;
        _userDetailsRepository = userDetailsRepository;
    }

    private Guid? GetContactId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out var id) ? id : null;
    }

    [HttpGet]
    public IActionResult GetAcceptedOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_clientRepository.GetOrdersByStatus(contactId.Value, 1, accepted: true, culture: Culture));
    }

    [HttpGet]
    public IActionResult GetPendingOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_clientRepository.GetOrdersByStatus(contactId.Value, 1, accepted: false, culture: Culture));
    }

    [HttpGet]
    public IActionResult GetCompletedOrders()
    {
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_clientRepository.GetOrdersByStatus(contactId.Value, 100000000, culture: Culture));
    }

    [HttpPost]
    public IActionResult SetDatesAndIssueDescription([FromBody] OrderRealizationDateRequest request)
    {
        if (request == null)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.SetDatesAndIssueDescription(contactId.Value, request);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult SetOrderOpinion([FromBody] OrderOpinionRequest request)
    {
        if (request == null)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.SetOrderOpinion(contactId.Value, request);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult CloseOrder([FromBody] CloseOrderRequest request)
    {
        if (request == null)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.CloseOrder(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult DeletePendingOrder([FromBody] DeleteOrderRequest request)
    {
        if (request == null)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetContactId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _clientRepository.DeletePendingOrder(contactId.Value, request.OrderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }
}
