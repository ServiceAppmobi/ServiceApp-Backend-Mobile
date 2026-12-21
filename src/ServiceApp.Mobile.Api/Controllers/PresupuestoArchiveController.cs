using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize(RoyalApps.Areas.api.Models.AccountModel.AccountType.ServiceProvider)]
public sealed class PresupuestoArchiveController : ApiControllerBase
{
    private readonly IUserDetailsRepository _users;
    private readonly IPresupuestoArchiveRepository _archive;

    public PresupuestoArchiveController(IUserDetailsRepository users, IPresupuestoArchiveRepository archive)
    { _users = users; _archive = archive; }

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
            var item = await _archive.CreateAsync(OwnerContactId(), request, ct);
            return Created($"/api/Presupuesto/Download/{item.Id}", item);
        }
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
