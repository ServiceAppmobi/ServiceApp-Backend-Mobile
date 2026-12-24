using System.Net;
using System.Globalization;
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
    private readonly IPaymentRepository _paymentRepository;
    private readonly IProviderArrivalRepository _arrivalRepository;

    public ProviderController(
        IProviderOrderRepository providerRepository,
        IUserDetailsRepository userDetailsRepository,
        IPaymentRepository paymentRepository,
        IProviderArrivalRepository arrivalRepository)
    {
        _providerRepository = providerRepository;
        _userDetailsRepository = userDetailsRepository;
        _paymentRepository = paymentRepository;
        _arrivalRepository = arrivalRepository;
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
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 100000000, culture: Culture));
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
        var order = _providerRepository.GetProviderOrders(contactId.Value, 100000000, accepted: null, culture: Culture)
            .FirstOrDefault(x => x.id == request.OrderId);
        return order == null ? NotFound() : Ok(order);
    }

    [HttpPost]
    public async Task<IActionResult> AcceptOrder([FromBody] OrderRequestBase request, CancellationToken ct)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetAccountId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var state = _providerRepository.GetAcceptanceState(contactId.Value, request.OrderId);
        if (state.AlreadyAccepted) return NoContent();
        if (!state.Found || !state.BelongsToProvider)
            return NotFound(new { status = "not_found", message = "Order not found for this provider." });
        if (state.IsUnavailable || state.IsInactive)
            return Conflict(new { status = "unavailable", message = "This order is no longer available for this provider." });

        if (state.PaymentRequired)
        {
            var details = _userDetailsRepository.GetByUserId(UserId);
            var verify = await _paymentRepository.VerifyAcceptancePaymentAsync(
                null, details?.StripeCustomerId, contactId.Value, request.OrderId, state.CountryName, ct);
            if (verify?.Outcome != "paid")
                return StatusCode(402, new
                {
                    status = verify?.Outcome ?? "pending",
                    accepted = false,
                    paid = false,
                    orderId = request.OrderId,
                    message = verify?.Message ?? "The acceptance fee must be paid before the order can be accepted."
                });
        }

        var result = _providerRepository.AcceptOrder(contactId.Value, request.OrderId);
        if (result == null || !result.IsSuccess)
            return BadRequest(result?.ErrorMessage ?? new ErrorMessage { Code = CommonConsts.E258, Message = "The order could not be accepted." });

        if (state.PaymentRequired)
        {
            var paid = _providerRepository.MarkOrderAsPaid(contactId.Value, request.OrderId);
            if (paid == null || !paid.IsSuccess)
                return Conflict(paid?.ErrorMessage ?? new ErrorMessage { Code = CommonConsts.E258, Message = "The payment was verified but the order could not be completed." });
        }

        return NoContent();
    }

    [HttpPost]
    public async Task<IActionResult> MarkOrderAsPaid([FromBody] OrderRequestBase request, CancellationToken ct)
    {
        if (request == null) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (request.OrderId == Guid.Empty && Guid.TryParse(request.id, out var orderId))
            request.OrderId = orderId;
        if (request.OrderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var contactId = GetAccountId();
        if (!contactId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var state = _providerRepository.GetAcceptanceState(contactId.Value, request.OrderId);
        if (state.AlreadyAccepted) return NoContent();
        if (!state.Found || !state.BelongsToProvider || state.IsUnavailable || state.IsInactive)
            return NotFound(new { status = "not_found", message = "Order not found for this provider or no longer available." });
        if (state.PaymentRequired)
        {
            var details = _userDetailsRepository.GetByUserId(UserId);
            var verify = await _paymentRepository.VerifyAcceptancePaymentAsync(
                null, details?.StripeCustomerId, contactId.Value, request.OrderId, state.CountryName, ct);
            if (verify?.Outcome != "paid")
                return StatusCode(402, new
                {
                    status = verify?.Outcome ?? "pending",
                    accepted = false,
                    paid = false,
                    orderId = request.OrderId,
                    message = verify?.Message ?? "The acceptance fee must be paid before the order can be completed."
                });
        }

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
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/Arrival/Orders")]
    public IActionResult GetArrivalOrders()
    {
        var contactId = GetAccountId();
        if (!contactId.HasValue)
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var now = DateTime.UtcNow;
        var orders = _providerRepository.GetProviderOrders(contactId.Value, 1, accepted: true, culture: Culture)
            .Where(order => order.lat.HasValue && order.lng.HasValue &&
                Math.Abs(order.lat.Value) <= 90 && Math.Abs(order.lng.Value) <= 180 &&
                (Math.Abs(order.lat.Value) > 0.0001 || Math.Abs(order.lng.Value) > 0.0001))
            .Select(order =>
            {
                var appointment = order.RealizationDate?.ToUniversalTime();
                var day = appointment?.Date ?? now.Date;
                return new
                {
                    id = order.id.ToString(),
                    active = order.StatusCode == 1,
                    latitude = order.lat,
                    longitude = order.lng,
                    appointmentUtc = appointment?.ToString("O", CultureInfo.InvariantCulture),
                    dayStartUtc = day.ToString("yyyy-MM-dd'T'00:00:00'Z'", CultureInfo.InvariantCulture),
                    dayEndUtc = day.AddDays(1).AddTicks(-1).ToString("O", CultureInfo.InvariantCulture)
                };
            })
            .ToList();

        return Ok(new { orders });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/Arrival/{id}/Location")]
    public async Task<IActionResult> UpdateArrivalLocation(
        [FromRoute] string id,
        [FromBody] ArrivalLocationRequest request,
        CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var orderId) || orderId == Guid.Empty || request == null)
            return BadRequest(new { status = "invalid_request" });

        if (request.Mock)
            return BadRequest(new { status = "mock_location_rejected", stop = false });

        if (!double.IsFinite(request.Latitude) || !double.IsFinite(request.Longitude) ||
            Math.Abs(request.Latitude) > 90 || Math.Abs(request.Longitude) > 180 ||
            (Math.Abs(request.Latitude) < 0.0001 && Math.Abs(request.Longitude) < 0.0001) ||
            !double.IsFinite(request.Accuracy) || request.Accuracy <= 0 || request.Accuracy > 100)
            return BadRequest(new { status = "invalid_location" });

        var now = DateTimeOffset.UtcNow;
        if (!request.CapturedUtc.HasValue ||
            request.CapturedUtc.Value > now.AddMinutes(2) ||
            now - request.CapturedUtc.Value.ToUniversalTime() > TimeSpan.FromSeconds(45))
            return BadRequest(new { status = "stale_location" });

        var providerId = GetAccountId();
        if (!providerId.HasValue)
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var acceptance = _providerRepository.GetAcceptanceState(providerId.Value, orderId);
        if (!acceptance.Found || !acceptance.BelongsToProvider || !acceptance.AlreadyAccepted || acceptance.IsUnavailable)
            return NotFound(new { status = "order_not_active", stop = true });

        OrderSummaryModel order;
        try { order = _providerRepository.GetOrderDetails(orderId); }
        catch { order = null; }
        if (order == null || order.StatusCode != 1)
            return NotFound(new { status = "order_not_active", stop = true });

        if (!order.lat.HasValue || !order.lng.HasValue ||
            !double.IsFinite(order.lat.Value) || !double.IsFinite(order.lng.Value))
            return Conflict(new { status = "destination_unavailable", stop = false });

        var distanceKm = CrmValueHelpers.DistanceKm(
            order.lat.Value, order.lng.Value, request.Latitude, request.Longitude);
        var outerInside = distanceKm <= 2.0;
        var innerInside = distanceKm <= 0.2;
        var arrived = await _arrivalRepository.SaveLocationAsync(
            orderId, providerId.Value, request, outerInside, innerInside, now, ct);

        return Ok(new
        {
            status = arrived ? "arrived" : outerInside ? "approaching" : "tracking",
            stop = arrived,
            distanceMeters = Math.Round(distanceKm * 1000, 1),
            updatedUtc = now.ToString("O", CultureInfo.InvariantCulture)
        });
    }

    [HttpGet]
    public IActionResult GetPendingOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 1, accepted: false, culture: Culture));
    }

    [HttpGet]
    public IActionResult GetAcceptedOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetProviderOrders(accountId.Value, 1, accepted: true, culture: Culture));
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
        var order = _providerRepository.GetProviderOrders(contactId.Value, 1, accepted: true, culture: Culture)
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
        var order = _providerRepository.GetProviderOrders(contactId.Value, 1, accepted: false, culture: Culture)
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
