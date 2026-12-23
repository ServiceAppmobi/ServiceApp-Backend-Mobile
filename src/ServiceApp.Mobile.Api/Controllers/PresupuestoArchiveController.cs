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
                !payment.Metadata.TryGetValue("purpose", out var purpose) || purpose != "presupuesto" ||
                !payment.Metadata.TryGetValue("user_id", out var paymentOwner) || paymentOwner != owner.ToString())
                return StatusCode(402, new { message = "Payment is not confirmed for this provider." });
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
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { message = ex.Message }); }
    }

    [HttpGet]
    [Route("/api/Presupuesto/AllQuotes")]
    public IActionResult AllQuotes([FromQuery] string search = "", [FromQuery] string sort = "newest")
    {
        try { return Ok(_archive.List(OwnerContactId(), search, sort)); }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
    }

    [HttpGet]
    [Route("/api/Presupuesto/Download/{id:guid}")]
    public async Task<IActionResult> Download(Guid id, CancellationToken ct)
    {
        try
        {
            var (content, fileName) = await _archive.DownloadAsync(OwnerContactId(), id, ct);
            return File(content, "application/pdf", fileName);
        }
        catch (UnauthorizedAccessException) { return Unauthorized(); }
        catch (KeyNotFoundException) { return NotFound(); }
    }
}
