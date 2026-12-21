using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public sealed record PresupuestoArchiveItem(
    Guid Id, string FileName, string CustomerName, string ServiceName,
    decimal Amount, string Currency, DateTime CreatedUtc, string Status);

public sealed record PresupuestoArchiveLineItem(string Name, decimal Price);

public sealed record PresupuestoArchiveRequest(
    string DocumentNumber, string CustomerName, string CustomerEmail,
    string ServiceName, string Address, string ProviderName,
    string Description, decimal Amount, string Currency, DateTime? DocumentDate,
    string Country = "", string CountryCode = "", string CountryLaw = "",
    string CountryDescription = "", string TaxId = "", string ProviderPhone = "",
    string ProviderEmail = "", string InstallationDate = "", string PaymentMethod = "",
    string PackageName = "inicio", decimal Labor = 0, decimal Materials = 0,
    decimal Discount = 0, IReadOnlyList<PresupuestoArchiveLineItem>? Services = null);

public interface IPresupuestoArchiveRepository
{
    Task<PresupuestoArchiveItem> CreateAsync(Guid ownerContactId, PresupuestoArchiveRequest request, CancellationToken ct);
    IReadOnlyList<PresupuestoArchiveItem> List(Guid ownerContactId, string search, string sort);
    Task<(byte[] Content, string FileName)> DownloadAsync(Guid ownerContactId, Guid documentId, CancellationToken ct);
}

/// <summary>
/// Stores quote PDFs in the configured SharePoint drive and a source-tagged
/// Dynamics annotation linked to the authenticated provider contact.
/// SharePoint credentials are supplied only through server configuration.
/// </summary>
public sealed class PresupuestoArchiveRepository : IPresupuestoArchiveRepository
{
    private const string SourcePrefix = "SERVICEAPP_PRESUPUESTO|";
    private readonly ICrmClientFactory _crm;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<PresupuestoArchiveRepository> _logger;

    public PresupuestoArchiveRepository(ICrmClientFactory crm, IConfiguration config,
        IHttpClientFactory http, ILogger<PresupuestoArchiveRepository> logger)
    { _crm = crm; _config = config; _http = http; _logger = logger; }

    public async Task<PresupuestoArchiveItem> CreateAsync(Guid ownerContactId, PresupuestoArchiveRequest request, CancellationToken ct)
    {
        Validate(request);
        var bytes = QuotePdf.Create(request);
        var id = Guid.NewGuid();
        var fileName = $"Presupuesto-{Safe(request.DocumentNumber)}-{id:N}.pdf";
        var drivePath = $"{ownerContactId:D}/{fileName}";
        await EnsureProviderFolderAsync(ownerContactId.ToString("D"), ct);
        var webUrl = await UploadToSharePointAsync(drivePath, bytes, ct);

        try
        {
            var service = _crm.CreateOrganizationService();
            var metadata = new
            {
                source = "Presupuesto", ownerContactId, documentId = id,
                fileName, sharePointPath = drivePath, webUrl,
                customerName = request.CustomerName, customerEmail = request.CustomerEmail,
                serviceName = request.ServiceName, amount = request.Amount,
                currency = request.Currency, createdUtc = DateTime.UtcNow,
                status = "created"
            };
            var note = new Entity("annotation")
            {
                ["subject"] = SourcePrefix + id.ToString("D"),
                ["notetext"] = JsonSerializer.Serialize(metadata),
                ["filename"] = fileName,
                ["mimetype"] = "application/pdf",
                // Keep the PDF available in the provider contact's Dynamics timeline
                // as a real annotation attachment, in addition to the SharePoint copy.
                ["documentbody"] = Convert.ToBase64String(bytes),
                ["objectid"] = new EntityReference("contact", ownerContactId)
            };
            service.Create(note);
        }
        catch
        {
            // Do not leave an unindexed document in SharePoint if CRM metadata fails.
            await DeleteFromSharePointAsync(drivePath, ct);
            throw;
        }

        return new PresupuestoArchiveItem(id, fileName, request.CustomerName,
            request.ServiceName, request.Amount, request.Currency, DateTime.UtcNow, "created");
    }

    public IReadOnlyList<PresupuestoArchiveItem> List(Guid ownerContactId, string search, string sort)
    {
        var service = _crm.CreateOrganizationService();
        var query = new QueryExpression("annotation")
        {
            ColumnSet = new ColumnSet("subject", "notetext", "filename", "createdon"),
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("objectid", ConditionOperator.Equal, ownerContactId);
        query.Criteria.AddCondition("subject", ConditionOperator.BeginsWith, SourcePrefix);
        query.AddOrder("createdon", sort.Equals("oldest", StringComparison.OrdinalIgnoreCase)
            ? OrderType.Ascending : OrderType.Descending);
        var items = service.RetrieveMultiple(query).Entities.Select(e =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.GetAttributeValue<string>("notetext") ?? "{}");
                var root = doc.RootElement;
                return new PresupuestoArchiveItem(
                    Guid.Parse(root.GetProperty("documentId").GetString()!),
                    e.GetAttributeValue<string>("filename") ?? "",
                    root.GetProperty("customerName").GetString() ?? "",
                    root.GetProperty("serviceName").GetString() ?? "",
                    root.GetProperty("amount").GetDecimal(),
                    root.GetProperty("currency").GetString() ?? "",
                    e.GetAttributeValue<DateTime>("createdon"),
                    root.GetProperty("status").GetString() ?? "created");
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Skipping malformed Presupuesto annotation {Id}", e.Id); return null; }
        }).Where(x => x != null).Cast<PresupuestoArchiveItem>();
        if (!string.IsNullOrWhiteSpace(search))
            items = items.Where(x => $"{x.CustomerName} {x.ServiceName} {x.FileName}".Contains(search, StringComparison.OrdinalIgnoreCase));
        return items.ToArray();
    }

    public async Task<(byte[] Content, string FileName)> DownloadAsync(Guid ownerContactId, Guid documentId, CancellationToken ct)
    {
        var service = _crm.CreateOrganizationService();
        var query = new QueryExpression("annotation")
        {
            ColumnSet = new ColumnSet("notetext", "filename"),
            TopCount = 1,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("objectid", ConditionOperator.Equal, ownerContactId);
        query.Criteria.AddCondition("subject", ConditionOperator.Equal, SourcePrefix + documentId.ToString("D"));
        var note = service.RetrieveMultiple(query).Entities.SingleOrDefault()
            ?? throw new KeyNotFoundException("Presupuesto document was not found.");
        using var json = JsonDocument.Parse(note.GetAttributeValue<string>("notetext") ?? "{}");
        var path = json.RootElement.GetProperty("sharePointPath").GetString()
            ?? throw new InvalidOperationException("SharePoint path is missing.");
        var content = await DownloadFromSharePointAsync(path, ct);
        return (content, note.GetAttributeValue<string>("filename") ?? "Presupuesto.pdf");
    }


    private async Task EnsureProviderFolderAsync(string folderName, CancellationToken ct)
    {
        var drive = Required("SharePoint:DriveId");
        var url = $"https://graph.microsoft.com/v1.0/drives/{Uri.EscapeDataString(drive)}/root/children";
        var payload = JsonSerializer.Serialize(new { name = folderName, folder = new { }, conflictBehavior = "fail" });
        using var response = await SendGraphAsync(HttpMethod.Post, url, Encoding.UTF8.GetBytes(payload), "application/json", ct);
        if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.Conflict) return;
        var body = await response.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException($"SharePoint provider folder could not be prepared: {(int)response.StatusCode} {body}");
    }

    private async Task<string> UploadToSharePointAsync(string path, byte[] bytes, CancellationToken ct)
    {
        var drive = Required("SharePoint:DriveId");
        var url = $"https://graph.microsoft.com/v1.0/drives/{Uri.EscapeDataString(drive)}/root:/{EncodePath(path)}:/content";
        using var response = await SendGraphAsync(HttpMethod.Put, url, bytes, "application/pdf", ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("webUrl", out var webUrl) ? webUrl.GetString() ?? "" : "";
    }

    private async Task<byte[]> DownloadFromSharePointAsync(string path, CancellationToken ct)
    {
        var drive = Required("SharePoint:DriveId");
        var url = $"https://graph.microsoft.com/v1.0/drives/{Uri.EscapeDataString(drive)}/root:/{EncodePath(path)}:/content";
        using var response = await SendGraphAsync(HttpMethod.Get, url, null, null, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task DeleteFromSharePointAsync(string path, CancellationToken ct)
    {
        try
        {
            var drive = Required("SharePoint:DriveId");
            var url = $"https://graph.microsoft.com/v1.0/drives/{Uri.EscapeDataString(drive)}/root:/{EncodePath(path)}";
            using var response = await SendGraphAsync(HttpMethod.Delete, url, null, null, ct);
        }
        catch (Exception ex) { _logger.LogError(ex, "Could not roll back SharePoint upload {Path}", path); }
    }

    private async Task<HttpResponseMessage> SendGraphAsync(HttpMethod method, string url, byte[]? body, string? contentType, CancellationToken ct)
    {
        var tenant = Required("SharePoint:TenantId");
        var appId = Required("SharePoint:ClientId");
        var secret = Required("SharePoint:ClientSecret");
        var app = ConfidentialClientApplicationBuilder.Create(appId).WithClientSecret(secret)
            .WithAuthority($"https://login.microsoftonline.com/{tenant}").Build();
        var token = await app.AcquireTokenForClient(new[] { "https://graph.microsoft.com/.default" }).ExecuteAsync(ct);
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        if (body != null) request.Content = new ByteArrayContent(body);
        if (request.Content != null && contentType != null) request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return await _http.CreateClient("SharePointGraph").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private string Required(string key) => _config[key] is { Length: > 0 } value && !value.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase)
        ? value : throw new InvalidOperationException($"{key} is not configured in the backend environment.");

    private static string EncodePath(string path) => string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
    private static string Safe(string value) => new string((value ?? "").Where(c => char.IsLetterOrDigit(c) || c == '-').Take(40).DefaultIfEmpty('0').ToArray());
    private static void Validate(PresupuestoArchiveRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.CustomerName) || string.IsNullOrWhiteSpace(r.ServiceName) || r.Amount < 0 ||
            string.IsNullOrWhiteSpace(r.Currency) || r.Currency.Length != 3)
            throw new ArgumentException("Customer, service, non-negative amount and ISO currency are required.");
    }
}

/// <summary>Small self-contained PDF writer; no native Linux dependency.</summary>
internal static class QuotePdf
{
    public static byte[] Create(PresupuestoArchiveRequest r)
    {
        var lines = new[] { "PRESUPUESTO", $"Documento: {r.DocumentNumber}", $"Fecha: {(r.DocumentDate ?? DateTime.UtcNow):yyyy-MM-dd}",
            $"Proveedor: {r.ProviderName}", $"Cliente: {r.CustomerName}", $"Email: {r.CustomerEmail}", $"Direccion: {r.Address}",
            $"Servicio: {r.ServiceName}", r.Description, $"TOTAL: {r.Amount:0.00} {r.Currency.ToUpperInvariant()}" };
        var y = 790;
        var stream = new StringBuilder("BT /F1 12 Tf 50 800 Td ");
        foreach (var line in lines)
        {
            stream.Append($"0 -{(y == 790 ? 0 : 24)} Td ({Escape(line)}) Tj ");
            y -= 24;
        }
        stream.Append("ET");
        var content = Encoding.ASCII.GetBytes(stream.ToString());
        var objects = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.ASCII.GetBytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            Join(Encoding.ASCII.GetBytes($"<< /Length {content.Length} >>\nstream\n"), content, Encoding.ASCII.GetBytes("\nendstream"))
        };
        using var ms = new MemoryStream();
        void Write(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        Write("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        for (var i = 0; i < objects.Count; i++) { offsets.Add(ms.Position); Write($"{i + 1} 0 obj\n"); ms.Write(objects[i]); Write("\nendobj\n"); }
        var xref = ms.Position; Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) Write($"{offset:0000000000} 00000 n \n");
        Write($"trailer << /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF");
        return ms.ToArray();
    }
    private static string Escape(string s) => (s ?? "").Normalize(NormalizationForm.FormD)
        .Where(c => c <= 255 && c != '(' && c != ')' && c != '\\').Aggregate(new StringBuilder(), (b,c) => b.Append(c)).ToString()
        .Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
    private static byte[] Join(params byte[][] arrays) { using var ms = new MemoryStream(); foreach (var a in arrays) ms.Write(a); return ms.ToArray(); }
}
