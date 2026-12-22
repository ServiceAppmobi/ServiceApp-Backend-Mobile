using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

public class CheckoutController : ApiControllerBase
{
    private readonly ICheckoutRepository _checkoutRepository;

    public CheckoutController(ICheckoutRepository checkoutRepository)
    {
        _checkoutRepository = checkoutRepository;
    }

    [HttpGet]
    public async Task<IActionResult> GetClientToken([FromQuery] string customerId = null)
    {
        try
        {
            var token = await _checkoutRepository.GenerateClientTokenAsync(customerId);
            return Ok(new { clientToken = token });
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.BadGateway, new { message = ex.Message });
        }
    }

    [HttpPost]
    [ApiAuthorize]
    public async Task<IActionResult> Checkout([FromBody] BraintreePaymentRequest payment)
    {
        if (payment == null || string.IsNullOrWhiteSpace(payment.Nonce) || payment.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        try
        {
            var result = await _checkoutRepository.CreateTransactionAsync(payment);
            return Ok(result);
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.BadGateway, new { isSuccess = false, message = ex.Message });
        }
    }

    [HttpPost]
    [ApiAuthorize]
    public IActionResult CreateInvoice([FromBody] BraintreePaymentRequest payment)
    {
        // Invoice persistence is not implemented in the mobile API; never
        // return a fake "created" success response.
        return StatusCode(StatusCodes.Status501NotImplemented,
            new { created = false, message = "Invoice creation is not configured on this API." });
    }

    [HttpGet]
    [ApiAuthorize]
    public async Task<IActionResult> GetBraintreeTransactionHistory([FromQuery] string customerId)
    {
        if (string.IsNullOrWhiteSpace(customerId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        try
        {
            var history = await _checkoutRepository.GetTransactionHistoryAsync(customerId);
            return Ok(history);
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.BadGateway, new { message = ex.Message });
        }
    }
}
