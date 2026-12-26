using System.Net;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using Stripe;
using AccountType = RoyalApps.Areas.api.Models.AccountModel.AccountType;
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
    private readonly IAccountRepository _accountRepository;
    private readonly IConfiguration _configuration;

    public ProviderController(
        IProviderOrderRepository providerRepository,
        IUserDetailsRepository userDetailsRepository,
        IAccountRepository accountRepository,
        IConfiguration configuration)
    {
        _providerRepository = providerRepository;
        _userDetailsRepository = userDetailsRepository;
        _accountRepository = accountRepository;
        _configuration = configuration;
    }

    private Guid? GetAccountId()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null) return null;
        // Provider orders are owned by the CRM company (account), not the
        // login contact. Keep the contact fallback for legacy rows: the
        // repository resolves its primary-contact account before querying.
        if (Guid.TryParse(details.AccountIdCrm, out var accountId)) return accountId;
        return Guid.TryParse(details.UserIdCrm, out var contactId) ? contactId : null;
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
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        return Ok(_providerRepository.GetOrderDetails(orderId));
    }

    [HttpPost]
    public IActionResult AcceptOrder([FromBody] OrderRequestBase request)
    {
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var pending = _providerRepository.GetPendingProviderOrders(accountId.Value)
            .FirstOrDefault(x => x.id == orderId);
        if (pending == null)
        {
            var accepted = _providerRepository.GetProviderOrders(accountId.Value, 1)
                .Any(x => x.id == orderId);
            return accepted ? NoContent() : NotFound(new { status = "not_found", accepted = false });
        }
        if (pending.isPaymentRequired)
            return StatusCode(StatusCodes.Status402PaymentRequired, new
            {
                status = "payment_required",
                accepted = false,
                paid = false,
                orderId = orderId,
                message = "Use /api/Provider/AcceptanceCheckout and verify the Stripe payment before accepting this order."
            });

        var result = _providerRepository.AcceptOrder(accountId.Value, orderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult MarkOrderAsPaid([FromBody] OrderRequestBase request)
    {
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var result = _providerRepository.MarkOrderAsPaid(orderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpPost]
    public IActionResult RejectOrder([FromBody] OrderRequestBase request)
    {
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var result = _providerRepository.RejectOrder(accountId.Value, orderId);
        return result.IsSuccess ? NoContent() : BadRequest(result.ErrorMessage);
    }

    [HttpGet]
    public IActionResult GetPendingOrders()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetPendingProviderOrders(accountId.Value));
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
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        return Ok(_providerRepository.GetOrderDetails(orderId));
    }

    [HttpPost]
    public IActionResult GetPendingOrderDetails([FromBody] OrderRequestBase request)
    {
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        if (orderId == Guid.Empty) return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        return Ok(_providerRepository.GetOrderDetails(orderId));
    }

    [HttpGet]
    public IActionResult GetOrderAcceptCost()
    {
        var accountId = GetAccountId();
        if (!accountId.HasValue) return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        return Ok(_providerRepository.GetOrderAcceptCost(accountId.Value));
    }

    private StripeClient CreatePaymentStripeClient()
    {
        var key = _configuration["AppSettings:StripeSecretKey"]
            ?? _configuration["Stripe:SecretKey"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripeSecretKey")
            ?? Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(key) || key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stripe secret key is not configured.");
        return new StripeClient(key);
    }

    private static Guid GetRequestOrderId(AcceptanceVerifyRequest request) =>
        request.OrderId != Guid.Empty ? request.OrderId : request.Id;

    private static string GetAcceptanceIntentId(AcceptanceVerifyRequest request) =>
        !string.IsNullOrWhiteSpace(request.AcceptanceId) ? request.AcceptanceId
        : !string.IsNullOrWhiteSpace(request.PaymentIntentId) ? request.PaymentIntentId
        : request.SessionId;

    private (Guid AccountId, Guid ContactId, string CustomerId)? GetPaymentIdentity()
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null
            || !Guid.TryParse(details.UserIdCrm, out var contactId)
            || contactId == Guid.Empty)
            return null;
        var accountId = GetAccountId();
        if (!accountId.HasValue) return null;
        return (accountId.Value, contactId, null);
    }

    private async Task<string> GetAcceptanceCustomerIdAsync(Guid contactId, CancellationToken ct)
    {
        return await _accountRepository.AddUserToStripeAsync(contactId, ct);
    }

    private (OrderSummaryModel Order, bool AlreadyAccepted) FindAcceptanceOrder(Guid accountId, Guid orderId)
    {
        var pending = _providerRepository.GetPendingProviderOrders(accountId)
            .FirstOrDefault(x => x.id == orderId);
        if (pending != null) return (pending, false);
        var accepted = _providerRepository.GetProviderOrders(accountId, 1)
            .FirstOrDefault(x => x.id == orderId);
        return (accepted, accepted != null);
    }

    private IActionResult AcceptedPaymentResponse(Guid orderId, bool pix = false) =>
        Ok(new { paymentRequired = false, status = pix ? "paid" : "accepted", accepted = true, paid = true, orderId });

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/AcceptanceCheckout")]
    public async Task<IActionResult> AcceptanceCheckout([FromBody] OrderRequestBase request, CancellationToken ct)
    {
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        if (orderId == Guid.Empty)
            return BadRequest(new { status = "invalid", message = "orderId is required." });
        var identity = GetPaymentIdentity();
        if (!identity.HasValue) return Unauthorized();
        var context = FindAcceptanceOrder(identity.Value.AccountId, orderId);
        if (context.AlreadyAccepted) return AcceptedPaymentResponse(orderId);
        if (context.Order == null) return NotFound(new { status = "not_found", accepted = false, paid = false });
        if (!context.Order.isPaymentRequired)
        {
            var accepted = _providerRepository.AcceptOrder(identity.Value.AccountId, orderId);
            return accepted.IsSuccess ? AcceptedPaymentResponse(orderId) : Conflict(new { status = "accept_failed", accepted = false });
        }

        try
        {
            var cost = _providerRepository.GetOrderAcceptCost(identity.Value.AccountId);
            if (cost == null || !cost.Value || !long.TryParse(cost.Price, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) || amount <= 0
                || string.IsNullOrWhiteSpace(cost.Currency))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { status = "price_unavailable", accepted = false, paid = false });

            var customerId = await GetAcceptanceCustomerIdAsync(identity.Value.ContactId, ct);
            if (string.IsNullOrWhiteSpace(customerId))
                return StatusCode(StatusCodes.Status502BadGateway, new { status = "customer_unavailable", accepted = false });

            var metadata = new Dictionary<string, string>
            {
                ["purpose"] = "service_request_acceptance",
                ["order_id"] = orderId.ToString(),
                ["provider_id"] = identity.Value.ContactId.ToString(),
                ["provider_account_id"] = identity.Value.AccountId.ToString(),
                ["amount_minor"] = amount.ToString(CultureInfo.InvariantCulture),
                ["currency"] = cost.Currency.ToLowerInvariant(),
                ["country"] = context.Order.country ?? string.Empty
            };
            var intent = await new PaymentIntentService(CreatePaymentStripeClient()).CreateAsync(
                new PaymentIntentCreateOptions
                {
                    Amount = amount,
                    Currency = cost.Currency.ToLowerInvariant(),
                    Customer = customerId,
                    PaymentMethodTypes = new List<string> { "card" },
                    Description = "ServiceApp order acceptance",
                    Metadata = metadata
                }, cancellationToken: ct);

            return Ok(new
            {
                paymentRequired = true,
                status = "pending_payment",
                accepted = false,
                paid = false,
                orderId = orderId,
                acceptanceId = intent.Id,
                paymentIntentId = intent.Id,
                clientSecret = intent.ClientSecret,
                customerId,
                currency = cost.Currency.ToUpperInvariant(),
                totalAmountMinor = amount,
                amountCents = amount,
                amount
            });
        }
        catch (StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "stripe_error", accepted = false, paid = false });
        }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "payment_error", accepted = false, paid = false });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/VerifyAcceptance")]
    public async Task<IActionResult> VerifyAcceptance([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        if (request == null || GetRequestOrderId(request) == Guid.Empty)
            return BadRequest(new { status = "invalid", paid = false });
        var orderId = GetRequestOrderId(request);
        var identity = GetPaymentIdentity();
        if (!identity.HasValue) return Unauthorized();
        var context = FindAcceptanceOrder(identity.Value.AccountId, orderId);
        if (context.AlreadyAccepted) return AcceptedPaymentResponse(orderId);
        if (context.Order == null) return NotFound(new { status = "not_found", paid = false });
        if (!context.Order.isPaymentRequired)
        {
            var acceptedNoFee = _providerRepository.AcceptOrder(identity.Value.AccountId, orderId);
            return acceptedNoFee.IsSuccess ? AcceptedPaymentResponse(orderId) : Conflict(new { status = "accept_failed", paid = false });
        }

        try
        {
            var cost = _providerRepository.GetOrderAcceptCost(identity.Value.AccountId);
            if (cost == null || !cost.Value || !long.TryParse(cost.Price, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { status = "price_unavailable", paid = false });
            var customerId = await GetAcceptanceCustomerIdAsync(identity.Value.ContactId, ct);
            if (string.IsNullOrWhiteSpace(customerId)) return Unauthorized();

            var stripe = CreatePaymentStripeClient();
            var service = new PaymentIntentService(stripe);
            var candidateIds = new HashSet<string>(StringComparer.Ordinal);
            var suppliedId = GetAcceptanceIntentId(request);
            if (!string.IsNullOrWhiteSpace(suppliedId)) candidateIds.Add(suppliedId.Trim());

            // PIX uses a separate PaymentIntent. Search only this provider's
            // Stripe customer and accept only a succeeded intent with matching
            // server-generated metadata, amount and currency.
            var listed = await service.ListAsync(new PaymentIntentListOptions
            {
                Customer = customerId,
                Limit = 100
            }, cancellationToken: ct);
            foreach (var item in listed.Data)
                if (item.Metadata != null
                    && item.Metadata.TryGetValue("purpose", out var purpose)
                    && purpose == "service_request_acceptance"
                    && item.Metadata.TryGetValue("order_id", out var ownerOrder)
                    && ownerOrder == orderId.ToString()
                    && item.Metadata.TryGetValue("provider_id", out var ownerProvider)
                    && ownerProvider == identity.Value.ContactId.ToString())
                    candidateIds.Add(item.Id);

            PaymentIntent paidIntent = null;
            foreach (var id in candidateIds)
            {
                PaymentIntent intent;
                try { intent = await service.GetAsync(id, cancellationToken: ct); }
                catch (StripeException) { continue; }
                var md = intent.Metadata;
                if (md == null
                    || !md.TryGetValue("purpose", out var purpose) || purpose != "service_request_acceptance"
                    || !md.TryGetValue("order_id", out var ownerOrder) || ownerOrder != orderId.ToString()
                    || !md.TryGetValue("provider_id", out var ownerProvider) || ownerProvider != identity.Value.ContactId.ToString()
                    || !string.Equals(intent.CustomerId, customerId, StringComparison.Ordinal)
                    || !md.TryGetValue("amount_minor", out var expectedAmount)
                    || expectedAmount != amount.ToString(CultureInfo.InvariantCulture)
                    || !md.TryGetValue("currency", out var expectedCurrency)
                    || !string.Equals(expectedCurrency, cost.Currency, StringComparison.OrdinalIgnoreCase)
                    || intent.Amount != amount
                    || !string.Equals(intent.Currency, cost.Currency, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase)
                    && (intent.AmountReceived <= 0 || intent.AmountReceived == amount))
                {
                    paidIntent = intent;
                    break;
                }
            }

            if (paidIntent == null)
                return StatusCode(StatusCodes.Status402PaymentRequired, new
                {
                    status = "pending",
                    paymentRequired = true,
                    accepted = false,
                    paid = false,
                    orderId,
                    message = "Stripe has not confirmed the acceptance payment."
                });

            var accepted = _providerRepository.AcceptOrder(identity.Value.AccountId, orderId);
            if (accepted.IsSuccess) return AcceptedPaymentResponse(orderId);
            var afterRace = FindAcceptanceOrder(identity.Value.AccountId, orderId);
            return afterRace.AlreadyAccepted ? AcceptedPaymentResponse(orderId)
                : Conflict(new { status = "accept_failed", accepted = false, paid = true, orderId });
        }
        catch (StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "stripe_error", accepted = false, paid = false });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/PixPayment/AcceptancePix")]
    public async Task<IActionResult> AcceptancePix([FromBody] AcceptancePixRequest request, CancellationToken ct)
    {
        var orderId = request != null && request.OrderId != Guid.Empty ? request.OrderId : request?.Id ?? Guid.Empty;
        var taxId = new string((request?.TaxId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (orderId == Guid.Empty || (taxId.Length != 11 && taxId.Length != 14)
            || string.IsNullOrWhiteSpace(request?.PayerName)
            || string.IsNullOrWhiteSpace(request?.PayerEmail) || !request.PayerEmail.Contains("@"))
            return BadRequest(new { status = "invalid", paid = false, message = "A payer name, valid email and CPF/CNPJ are required." });

        var identity = GetPaymentIdentity();
        if (!identity.HasValue) return Unauthorized();
        var context = FindAcceptanceOrder(identity.Value.AccountId, orderId);
        if (context.AlreadyAccepted)
            return Ok(new { status = "paid", accepted = true, paid = true, orderId, pixCode = string.Empty });
        if (context.Order == null) return NotFound(new { status = "not_found", paid = false });
        if (!context.Order.isPaymentRequired)
        {
            var accepted = _providerRepository.AcceptOrder(identity.Value.AccountId, orderId);
            return accepted.IsSuccess
                ? Ok(new { status = "paid", accepted = true, paid = true, orderId, pixCode = string.Empty })
                : Conflict(new { status = "accept_failed", accepted = false, paid = false });
        }

        try
        {
            var cost = _providerRepository.GetOrderAcceptCost(identity.Value.AccountId);
            if (cost == null || !cost.Value || !string.Equals(cost.Currency, "BRL", StringComparison.OrdinalIgnoreCase)
                || !(string.Equals(context.Order.country, "Brazil", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(context.Order.country, "Brasil", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(context.Order.country, "BR", StringComparison.OrdinalIgnoreCase))
                || !long.TryParse(cost.Price, NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
                return BadRequest(new { status = "pix_unavailable", accepted = false, paid = false, message = "PIX is available only for Brazilian BRL orders." });

            var customerId = await GetAcceptanceCustomerIdAsync(identity.Value.ContactId, ct);
            if (string.IsNullOrWhiteSpace(customerId)) return StatusCode(502, new { status = "customer_unavailable" });
            var options = new PaymentIntentCreateOptions
            {
                Amount = amount,
                Currency = "brl",
                Customer = customerId,
                PaymentMethodTypes = new List<string> { "pix" },
                Confirm = true,
                Description = "ServiceApp order acceptance",
                Metadata = new Dictionary<string, string>
                {
                    ["purpose"] = "service_request_acceptance",
                    ["order_id"] = orderId.ToString(),
                    ["provider_id"] = identity.Value.ContactId.ToString(),
                    ["provider_account_id"] = identity.Value.AccountId.ToString(),
                    ["amount_minor"] = amount.ToString(CultureInfo.InvariantCulture),
                    ["currency"] = "brl",
                    ["country"] = context.Order.country ?? "Brazil",
                    ["method"] = "pix",
                    ["tax_id"] = taxId
                }
            };
            options.AddExtraParam("payment_method_data[type]", "pix");
            options.AddExtraParam("payment_method_data[billing_details][name]", request.PayerName.Trim());
            options.AddExtraParam("payment_method_data[billing_details][email]", request.PayerEmail.Trim());
            var intent = await new PaymentIntentService(CreatePaymentStripeClient()).CreateAsync(options, cancellationToken: ct);
            var nextAction = intent.RawJObject?["next_action"] as JObject;
            var pixDisplay = nextAction?["pix_display_qr_code"] as JObject;
            var pixCode = (string)pixDisplay?["data"] ?? string.Empty;
            var qrImageUrl = (string)pixDisplay?["image_url_png"] ?? (string)pixDisplay?["image_url_svg"];
            var expiresAt = (long?)pixDisplay?["expires_at"];
            var status = string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ? "paid" : intent.Status;
            return Ok(new
            {
                status,
                accepted = false,
                paid = status == "paid",
                orderId,
                acceptanceId = intent.Id,
                paymentIntentId = intent.Id,
                pixCode,
                qrImageUrl,
                expiresAt,
                currency = "BRL",
                totalAmountMinor = amount,
                amountCents = amount
            });
        }
        catch (StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "stripe_error", accepted = false, paid = false });
        }
    }


    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/CancelAcceptance")]
    public async Task<IActionResult> CancelAcceptance([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        if (request == null || GetRequestOrderId(request) == Guid.Empty)
            return BadRequest(new { status = "invalid", accepted = false });
        var orderId = GetRequestOrderId(request);
        var identity = GetPaymentIdentity();
        if (!identity.HasValue) return Unauthorized();
        var context = FindAcceptanceOrder(identity.Value.AccountId, orderId);
        if (context.AlreadyAccepted) return AcceptedPaymentResponse(orderId);

        var intentId = GetAcceptanceIntentId(request);
        if (string.IsNullOrWhiteSpace(intentId))
            return BadRequest(new { status = "invalid", accepted = false, message = "acceptanceId is required." });

        try
        {
            var customerId = await GetAcceptanceCustomerIdAsync(identity.Value.ContactId, ct);
            var service = new PaymentIntentService(CreatePaymentStripeClient());
            var intent = await service.GetAsync(intentId, cancellationToken: ct);
            var metadata = intent.Metadata;
            if (metadata == null
                || !metadata.TryGetValue("purpose", out var purpose) || purpose != "service_request_acceptance"
                || !metadata.TryGetValue("order_id", out var ownerOrder) || ownerOrder != orderId.ToString()
                || !metadata.TryGetValue("provider_id", out var ownerProvider) || ownerProvider != identity.Value.ContactId.ToString()
                || !string.Equals(intent.CustomerId, customerId, StringComparison.Ordinal))
                return NotFound(new { status = "not_found", accepted = false });

            if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
                return Conflict(new { status = "already_paid", accepted = false, paid = true, orderId });

            if (intent.Status == "canceled")
                return Ok(new { status = "canceled", accepted = false, paid = false, orderId });

            var canceled = await service.CancelAsync(intentId, cancellationToken: ct);
            return Ok(new { status = canceled.Status, accepted = false, paid = false, orderId });
        }
        catch (StripeException)
        {
            return Conflict(new { status = "cannot_cancel", accepted = false, paid = false, orderId });
        }
    }

}
