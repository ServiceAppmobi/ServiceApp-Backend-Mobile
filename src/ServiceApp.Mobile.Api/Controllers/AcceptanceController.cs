using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize(AccountType.ServiceProvider)]
public class AcceptanceController : ApiControllerBase
{
    private readonly AcceptancePayments _payments;
    private readonly IUserDetailsRepository _users;
    private readonly ILogger<AcceptanceController> _logger;
    public AcceptanceController(AcceptancePayments payments, IUserDetailsRepository users, ILogger<AcceptanceController> logger)
        => (_payments, _users, _logger) = (payments, users, logger);

    private async Task<IActionResult> Run(Guid orderId, Func<Guid, Task<IActionResult>> operation)
    {
        if (orderId == Guid.Empty) return BadRequest(new { message = "Order ID is required." });
        if (!Guid.TryParse(_users.GetByUserId(UserId)?.UserIdCrm, out var contact) || contact == Guid.Empty) return Unauthorized();
        try { return await operation(contact); }
        catch (PaymentConflict ex) { return Conflict(new { status = "conflict", accepted = false, paid = false, message = ex.Message }); }
        catch (Exception ex) { _logger.LogError("Acceptance operation failed for {OrderId}: {ErrorType}", orderId, ex.GetType().Name); return StatusCode(503, new { status = "error", accepted = false, paid = false, message = "Unable to verify or complete payment. Retry without making a second payment." }); }
    }

    [HttpPost("/api/Provider/AcceptanceCheckout")]
    public Task<IActionResult> Checkout([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var id = request == null ? Guid.Empty : request.Id != Guid.Empty ? request.Id : request.OrderId;
        return Run(id, async contact => Ok(await _payments.Checkout(contact, id, ct)));
    }

    [HttpPost("/api/Provider/VerifyAcceptance")]
    public Task<IActionResult> Verify([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var id = request == null ? Guid.Empty : request.Id != Guid.Empty ? request.Id : request.OrderId;
        return Run(id, async contact =>
        {
            var result = await _payments.Verify(contact, id, request.AcceptanceId ?? request.SessionId, ct);
            return result.Accepted ? Ok(new { status = "accepted", paid = result.Paid, accepted = true, orderId = id })
                : StatusCode(402, new { status = "payment_pending", paid = false, accepted = false, orderId = id });
        });
    }

    [HttpPost("/api/Provider/CancelAcceptance")]
    public Task<IActionResult> Cancel([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var id = request == null ? Guid.Empty : request.Id != Guid.Empty ? request.Id : request.OrderId;
        return Run(id, async contact => Ok(await _payments.Cancel(contact, id, request.AcceptanceId ?? request.SessionId, ct)));
    }

    [HttpPost("/api/PixPayment/AcceptancePix")]
    public Task<IActionResult> Pix([FromBody] AcceptancePixRequest request, CancellationToken ct)
    {
        var id = request == null ? Guid.Empty : request.Id != Guid.Empty ? request.Id : request.OrderId;
        return Run(id, async contact =>
        {
            if (string.IsNullOrWhiteSpace(request.PayerName) || string.IsNullOrWhiteSpace(request.PayerEmail) || !request.PayerEmail.Contains('@') || string.IsNullOrWhiteSpace(request.AcceptanceId))
                return BadRequest(new { message = "Payer name, e-mail and acceptance payment ID are required." });
            // CPF/CNPJ is not persisted in metadata; Stripe handles any additional required identity fields.
            return Ok(await _payments.Pix(contact, id, request.AcceptanceId, request.PayerName.Trim(), request.PayerEmail.Trim(), ct));
        });
    }
}
