using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Stripe;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize(RoyalApps.Areas.api.Models.AccountModel.AccountType.ServiceProvider)]
public sealed class PresupuestoArchiveController : ApiControllerBase
{
    private readonly IUserDetailsRepository _users;
    private readonly IPresupuestoArchiveRepository _archive;
    private readonly IConfiguration _configuration;

    public PresupuestoArchiveController(IUserDetailsRepository users, IPresupuestoArchiveRepository archive, IConfiguration configuration)
    { _users = users; _archive = archive; _configuration = configuration; }

    private Guid OwnerContactId()
    {
        var detail = _users.GetByUserId(UserId);
        if (detail == null || !Guid.TryParse(detail.UserIdCrm, out var id))
            throw new UnauthorizedAccessException("Authenticated CRM contact is unavailable.");
        return id;
    }

    [HttpPost]
    [Route("/api/Presupuesto/Archive")]
    public async Task<IActionResult> Archive([FromBody] PresupuestoArchiveRequestDto request, CancellationToken ct)
    {
        if (request == null) return BadRequest(new { message = "Document data is required." });
        try
        {
            var owner = OwnerContactId();
            if (string.IsNullOrWhiteSpace(request.PaymentIntentId)) return BadRequest(new { message = "A confirmed PaymentIntent is required." });
            var stripeKey = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"] ?? _configuration["Stripe_Secret_Key"];
            if (string.IsNullOrWhiteSpace(stripeKey)) return StatusCode(503, new { message = "Stripe is not configured." });
            var payment = await new PaymentIntentService(new StripeClient(stripeKey)).GetAsync(request.PaymentIntentId, cancellationToken: ct);
            if (!string.Equals(payment.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ||
                !payment.Metadata.TryGetValue("purpose", out var purpose) ||
                !string.Equals(purpose, "presupuesto", StringComparison.OrdinalIgnoreCase) ||
                !payment.Metadata.TryGetValue("user_id", out var paymentOwner) ||
                !string.Equals(paymentOwner, owner.ToString(), StringComparison.OrdinalIgnoreCase))
                return StatusCode(402, new { message = "Payment is not confirmed for this provider." });

            if (!payment.Metadata.TryGetValue("plan", out var paidPlan) ||
                !payment.Metadata.TryGetValue("document_count", out var paidCountText) ||
                !int.TryParse(paidCountText, out var paidCount) ||
                paidCount != (string.Equals(paidPlan, "COMPLETO", StringComparison.OrdinalIgnoreCase) ? 3 : 1))
                return Conflict(new { message = "Paid package entitlement is missing or invalid." });

            if (!payment.Metadata.TryGetValue("amount_minor", out var amountText) ||
                !long.TryParse(amountText, out var expectedAmount) || expectedAmount <= 0 ||
                !payment.Metadata.TryGetValue("currency", out var expectedCurrency) ||
                !string.Equals(payment.Currency, expectedCurrency, StringComparison.OrdinalIgnoreCase) ||
                (payment.AmountReceived > 0 ? payment.AmountReceived : payment.Amount) != expectedAmount)
                return Conflict(new { message = "Payment amount or currency does not match its server-created metadata." });

            if (!payment.Metadata.TryGetValue("price_source", out var priceSource) ||
                (priceSource != "catalogue" &&
                 (!payment.Metadata.TryGetValue("price_id", out var configuredPriceId) || string.IsNullOrWhiteSpace(configuredPriceId))))
                return Conflict(new { message = "The paid Stripe price binding is incomplete." });

            var requestedPlan = (request.PackageName ?? "").Trim().ToUpperInvariant();
            if (requestedPlan == "PRO") requestedPlan = "COMPLETO";
            if (requestedPlan is not ("INICIO" or "COMPLETO") ||
                !string.Equals(requestedPlan, paidPlan, StringComparison.OrdinalIgnoreCase) ||
                paidCount != (requestedPlan == "COMPLETO" ? 3 : 1))
                return Conflict(new { message = "Requested document package does not match the paid entitlement." });

            var archiveRequest = new RoyalApps.Repositories.PresupuestoArchiveRequest(
                request.DocumentNumber, request.CustomerName, request.CustomerEmail,
                request.ServiceName, request.Address, request.ProviderName,
                request.Description, request.Amount, request.Currency, request.DocumentDate,
                request.Date, request.Country, request.CountryCode, request.CountryLaw, request.CountryDescription,
                request.TaxId, request.ProviderPhone, request.ProviderEmail, request.InstallationDate,
                request.PaymentMethod, request.PackageName,
                request.Labor, request.Materials, request.Discount,
                (request.Services ?? []).Select(s => new PresupuestoArchiveLineItem(s.Name, s.Price)).ToArray(),
                request.PaymentIntentId);
            var item = await _archive.CreateAsync(owner, archiveRequest, ct);
            return Created($"/api/Presupuesto/Download/{item.Id}", item);
        }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
        catch (StripeException) { return NotFound(new { message = "PaymentIntent was not found or is unavailable." }); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { message = ex.Message }); }
        catch (HttpRequestException) { return StatusCode(503, new { message = "The cloud document store is temporarily unavailable." }); }
    }

    [HttpGet]
    [Route("/api/Presupuesto/AllQuotes")]
    public IActionResult AllQuotes([FromQuery] string search = "", [FromQuery] string sort = "newest")
    {
        try { return Ok(new { documents = _archive.List(OwnerContactId(), search, sort) }); }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
    }

    [HttpGet]
    [Route("/api/Presupuesto/Download/{id:guid}")]
    public async Task<IActionResult> Download(Guid id, [FromQuery] string documentType = "presupuesto", CancellationToken ct = default)
    {
        try
        {
            var (content, fileName) = await _archive.DownloadAsync(OwnerContactId(), id, documentType, ct);
            return File(content, "application/pdf", fileName);
        }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (FileNotFoundException) { return NotFound(); }
        catch (HttpRequestException) { return StatusCode(503, new { message = "The cloud document store is temporarily unavailable." }); }
    }
}
