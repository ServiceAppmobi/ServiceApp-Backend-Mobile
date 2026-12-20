using System.Net;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize(AccountType.ServiceProvider)]
public class PresupuestoController : ApiControllerBase
{
    private readonly IPaymentRepository _paymentRepository;
    private readonly IAccountRepository _accountRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;

    public PresupuestoController(
        IPaymentRepository paymentRepository,
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository)
    {
        _paymentRepository = paymentRepository;
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
    }

    [HttpPost]
    [Route("/api/Presupuesto/CreatePaymentIntent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] PresupuestoCreatePaymentIntentRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var details = _userDetailsRepository.GetByUserId(UserId);
        string customerId = null;
        if (details != null && Guid.TryParse(details.UserIdCrm, out var contactId))
            customerId = _accountRepository.GetUserData(contactId, Culture)?.StripeCustomerId;

        var result = await _paymentRepository.CreatePaymentIntentAsync(customerId, new BeginPaymentRequest
        {
            OrderId = request.OrderId,
            Amount = request.Amount,
            Currency = request.Currency,
            Description = request.Description ?? "Presupuesto Payment"
        }, ct);

        return Ok(result);
    }

    [HttpPost]
    [Route("/api/Presupuesto/ConfirmPayment")]
    public async Task<IActionResult> ConfirmPayment([FromBody] PresupuestoConfirmPaymentRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PaymentIntentId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var result = await _paymentRepository.ConfirmPaymentIntentAsync(request.PaymentIntentId, ct);
        return Ok(result);
    }

    [HttpPost]
    [Route("/api/Presupuesto/CancelPayment")]
    public IActionResult CancelPayment([FromBody] PresupuestoConfirmPaymentRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PaymentIntentId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        return Ok(new { cancelled = true, paymentIntentId = request.PaymentIntentId });
    }
}
