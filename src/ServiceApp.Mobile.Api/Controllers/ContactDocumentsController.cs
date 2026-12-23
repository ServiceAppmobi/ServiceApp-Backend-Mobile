using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Infrastructure.SharePoint;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

[ApiAuthorize]
public sealed class ContactDocumentsController : ApiControllerBase
{
    private readonly IUserDetailsRepository _users;
    private readonly IContactDocumentService _documents;

    public ContactDocumentsController(IUserDetailsRepository users, IContactDocumentService documents)
    {
        _users = users;
        _documents = documents;
    }

    [HttpGet]
    [Route("/api/file/getall")]
    public Task<IActionResult> GetAll(CancellationToken ct) => List(ContactDocumentCategory.FileManager, ct);

    [HttpPost]
    [Route("/api/file/DownloadFile")]
    public Task<IActionResult> DownloadFile([FromBody] string itemId, CancellationToken ct) =>
        Download(ContactDocumentCategory.FileManager, itemId, ct);

    [HttpPost]
    [Route("/api/file/UploadFile")]
    [RequestSizeLimit(26 * 1024 * 1024)]
    public Task<IActionResult> UploadFile([FromForm] IFormFile file, CancellationToken ct) =>
        Upload(ContactDocumentCategory.FileManager, file, ct);

    [HttpDelete]
    [Route("/api/file/DeleteFile/{itemId}")]
    public Task<IActionResult> DeleteFile(string itemId, CancellationToken ct) =>
        Delete(ContactDocumentCategory.FileManager, itemId, ct);

    [HttpGet]
    [Route("/api/Presupuesto/GetDocuments")]
    public Task<IActionResult> GetPresupuestoDocuments(CancellationToken ct) => List(ContactDocumentCategory.Presupuesto, ct);

    [HttpPost]
    [Route("/api/Presupuesto/UploadDocument")]
    [RequestSizeLimit(26 * 1024 * 1024)]
    public Task<IActionResult> UploadPresupuestoDocument([FromForm] IFormFile file, CancellationToken ct) =>
        Upload(ContactDocumentCategory.Presupuesto, file, ct);

    [HttpPost]
    [Route("/api/Presupuesto/DownloadDocument")]
    public Task<IActionResult> DownloadPresupuestoDocument([FromBody] string itemId, CancellationToken ct) =>
        Download(ContactDocumentCategory.Presupuesto, itemId, ct);

    [HttpDelete]
    [Route("/api/Presupuesto/DeleteDocument/{itemId}")]
    public Task<IActionResult> DeletePresupuestoDocument(string itemId, CancellationToken ct) =>
        Delete(ContactDocumentCategory.Presupuesto, itemId, ct);

    [HttpGet]
    [Route("/api/AIReceptionist/GetDocuments")]
    public Task<IActionResult> GetReceptionistDocuments(CancellationToken ct) => List(ContactDocumentCategory.AiReceptionist, ct);

    [HttpPost]
    [Route("/api/AIReceptionist/UploadDocument")]
    [RequestSizeLimit(26 * 1024 * 1024)]
    public Task<IActionResult> UploadReceptionistDocument([FromForm] IFormFile file, CancellationToken ct) =>
        Upload(ContactDocumentCategory.AiReceptionist, file, ct);

    [HttpPost]
    [Route("/api/AIReceptionist/DownloadDocument")]
    public Task<IActionResult> DownloadReceptionistDocument([FromBody] string itemId, CancellationToken ct) =>
        Download(ContactDocumentCategory.AiReceptionist, itemId, ct);

    [HttpDelete]
    [Route("/api/AIReceptionist/DeleteDocument/{itemId}")]
    public Task<IActionResult> DeleteReceptionistDocument(string itemId, CancellationToken ct) =>
        Delete(ContactDocumentCategory.AiReceptionist, itemId, ct);

    private async Task<IActionResult> List(ContactDocumentCategory category, CancellationToken ct)
    {
        var contactId = GetContactId();
        if (contactId == Guid.Empty) return Unauthorized();
        try
        {
            var files = await _documents.ListAsync(contactId, category, ct);
            // Preserve the Android File model's legacy name/url/lastModified contract.
            return Ok(files.Select(f => new
            {
                name = f.Name,
                url = BuildDownloadToken(f),
                lastModified = f.LastModified,
                size = f.Size,
                contentType = f.ContentType
            }));
        }
        catch (FileNotFoundException) { return Ok(Array.Empty<object>()); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (HttpRequestException) { return StatusCode(502, new { error = "Document storage is temporarily unavailable." }); }
    }

    private async Task<IActionResult> Upload(ContactDocumentCategory category, IFormFile file, CancellationToken ct)
    {
        if (file == null || file.Length <= 0) return BadRequest(new { error = "A non-empty file is required." });
        var contactId = GetContactId();
        if (contactId == Guid.Empty) return Unauthorized();
        try
        {
            await using var stream = file.OpenReadStream();
            var saved = await _documents.UploadAsync(contactId, category, file.FileName, file.ContentType, stream, file.Length, ct);
            return Ok(new { id = saved.Id, name = saved.Name, url = BuildDownloadToken(saved), lastModified = saved.LastModified });
        }
        catch (InvalidDataException ex) { return BadRequest(new { error = ex.Message }); }
        catch (ArgumentOutOfRangeException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (HttpRequestException) { return StatusCode(502, new { error = "Document storage is temporarily unavailable." }); }
    }

    private async Task<IActionResult> Download(ContactDocumentCategory category, string itemId, CancellationToken ct)
    {
        var contactId = GetContactId();
        if (contactId == Guid.Empty) return Unauthorized();
        try
        {
            var parsedItemId = ParseDownloadToken(itemId);
            var result = await _documents.DownloadAsync(contactId, category, parsedItemId, ct);
            return File(result.Content, result.ContentType, result.FileName);
        }
        catch (FileNotFoundException) { return NotFound(); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (HttpRequestException) { return StatusCode(502, new { error = "Document storage is temporarily unavailable." }); }
    }

    private async Task<IActionResult> Delete(ContactDocumentCategory category, string itemId, CancellationToken ct)
    {
        var contactId = GetContactId();
        if (contactId == Guid.Empty) return Unauthorized();
        try
        {
            await _documents.DeleteAsync(contactId, category, itemId, ct);
            return NoContent();
        }
        catch (FileNotFoundException) { return NotFound(); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (HttpRequestException) { return StatusCode(502, new { error = "Document storage is temporarily unavailable." }); }
    }

    private static string BuildDownloadToken(ContactDocumentItem file) => $"{file.Id}/{file.Name}";

    private static string ParseDownloadToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("A document identifier is required.");
        var separator = token.IndexOf('/');
        var id = separator >= 0 ? token[..separator] : token;
        if (id.Length > 512 || id.Any(char.IsControl)) throw new ArgumentException("Invalid document identifier.");
        return id;
    }

    private Guid GetContactId()
    {
        var details = _users.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out var contactId) ? contactId : Guid.Empty;
    }
}
