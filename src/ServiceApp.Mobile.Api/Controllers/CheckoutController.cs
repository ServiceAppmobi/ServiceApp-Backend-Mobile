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
        var token = await _checkoutRepository.GenerateClientTokenAsync(customerId);
        return Ok(new { clientToken = token });
    }

    [HttpPost]
    [ApiAuthorize]
    public async Task<IActionResult> Checkout([FromBody] BraintreePaymentRequest payment)
    {
        if (payment == null || string.IsNullOrWhiteSpace(payment.Nonce) || payment.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var result = await _checkoutRepository.CreateTransactionAsync(payment);
        return Ok(result);
    }

    [HttpPost]
    public IActionResult CreateInvoice([FromBody] BraintreePaymentRequest payment)
    {
        // Do not report a successful invoice when no CRM invoice has been created.
        return StatusCode(StatusCodes.Status501NotImplemented,
            new { message = "Invoice creation is performed by the verified payment workflow." });
    }

    [HttpGet]
    [ApiAuthorize]
    public IActionResult GetBraintreeTransactionHistory([FromQuery] string customerId)
    {
        if (string.IsNullOrWhiteSpace(customerId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        return Ok(_checkoutRepository.SearchTransactions(customerId));
    }
}
