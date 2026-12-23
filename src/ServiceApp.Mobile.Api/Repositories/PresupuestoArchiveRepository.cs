using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Infrastructure.SharePoint;

namespace RoyalApps.Repositories;

public sealed record PresupuestoArchiveItem(
    Guid Id, string FileName, string CustomerName, string ServiceName,
    decimal Amount, string Currency, DateTime CreatedUtc, string Status);

public sealed record PresupuestoArchiveLineItem(string Name, decimal Price);

public sealed record PresupuestoArchiveRequest(
    string DocumentNumber, string CustomerName, string CustomerEmail,
    string ServiceName, string Address, string ProviderName,
    string Description, decimal Amount, string Currency, DateTime? DocumentDate,
    string DateText = "", string Country = "", string CountryCode = "", string CountryLaw = "",
    string CountryDescription = "", string TaxId = "", string ProviderPhone = "",
    string ProviderEmail = "", string InstallationDate = "", string PaymentMethod = "",
    string PackageName = "inicio", decimal Labor = 0, decimal Materials = 0,
    decimal Discount = 0, IReadOnlyList<PresupuestoArchiveLineItem>? Services = null, string PaymentIntentId = "");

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
    private readonly IContactDocumentService _contactDocuments;

    public PresupuestoArchiveRepository(ICrmClientFactory crm, IConfiguration config,
        IHttpClientFactory http, ILogger<PresupuestoArchiveRepository> logger,
        IContactDocumentService contactDocuments)
    { _crm = crm; _config = config; _http = http; _logger = logger; _contactDocuments = contactDocuments; }

    public async Task<PresupuestoArchiveItem> CreateAsync(Guid ownerContactId, PresupuestoArchiveRequest request, CancellationToken ct)
    {
        Validate(request);
        if (!string.IsNullOrWhiteSpace(request.PaymentIntentId))
        {
            var existing = FindByPaymentIntent(ownerContactId, request.PaymentIntentId);
            if (existing != null) return existing;
        }
        var bytes = QuotePdf.Create(request);
        var id = StableDocumentId(ownerContactId, request.PaymentIntentId);
        var fileName = $"Presupuesto-{Safe(request.DocumentNumber)}-{id:N}.pdf";
        ContactDocumentItem uploaded;
        using (var stream = new MemoryStream(bytes))
        {
            uploaded = await _contactDocuments.UploadAsync(
                ownerContactId, ContactDocumentCategory.Presupuesto,
                fileName, "application/pdf", stream, bytes.LongLength, ct);
        }

        try
        {
            var service = _crm.CreateOrganizationService();
            var metadata = new
            {
                source = "Presupuesto", ownerContactId, documentId = id, paymentIntentId = request.PaymentIntentId,
                fileName, sharePointItemId = uploaded.Id,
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
                ["documentbody"] = Convert.ToBase64String(bytes),
                ["objectid"] = new EntityReference("contact", ownerContactId)
            };
            service.Create(note);
        }
        catch (Exception ex)
        {
            // Two retries may race. The deterministic annotation ID makes the CRM
            // create unique per owner + Stripe PaymentIntent. If the other request
            // won, return its record and keep the shared SharePoint object intact.
            var raced = FindByPaymentIntent(ownerContactId, request.PaymentIntentId);
            if (raced != null)
            {
                _logger.LogInformation(ex, "Presupuesto archive retry resolved to existing document {DocumentId}", raced.Id);
                return raced;
            }

            // Roll back only this category's item under the authenticated CRM contact.
            try
            {
                await _contactDocuments.DeleteAsync(ownerContactId, ContactDocumentCategory.Presupuesto,
                    uploaded.Id, CancellationToken.None);
            }
            catch (Exception cleanupError)
            {
                _logger.LogError(cleanupError, "Could not remove orphaned Presupuesto SharePoint item {ItemId}", uploaded.Id);
            }
            throw;
        }

        return new PresupuestoArchiveItem(id, fileName, request.CustomerName,
            request.ServiceName, request.Amount, request.Currency, DateTime.UtcNow, "created");
    }

    private static Guid StableDocumentId(Guid ownerContactId, string paymentIntentId)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            throw new ArgumentException("A Stripe PaymentIntent is required.", nameof(paymentIntentId));
        var input = Encoding.UTF8.GetBytes($"{ownerContactId:D}|{paymentIntentId.Trim()}");
        var hash = SHA256.HashData(input);
        return new Guid(hash.AsSpan(0, 16));
    }

    private PresupuestoArchiveItem? FindByPaymentIntent(Guid ownerContactId, string paymentIntentId)
    {
        var service = _crm.CreateOrganizationService();
        var query = new QueryExpression("annotation")
        {
            ColumnSet = new ColumnSet("subject", "notetext", "filename", "createdon"),
            Criteria = new FilterExpression(LogicalOperator.And),
            TopCount = 5000
        };
        query.Criteria.AddCondition("objectid", ConditionOperator.Equal, ownerContactId);
        query.Criteria.AddCondition("subject", ConditionOperator.BeginsWith, SourcePrefix);
        foreach (var note in service.RetrieveMultiple(query).Entities)
        {
            try
            {
                using var json = JsonDocument.Parse(note.GetAttributeValue<string>("notetext") ?? "{}");
                var root = json.RootElement;
                if (!root.TryGetProperty("paymentIntentId", out var stored) ||
                    !string.Equals(stored.GetString(), paymentIntentId, StringComparison.Ordinal)) continue;
                return new PresupuestoArchiveItem(
                    Guid.Parse(root.GetProperty("documentId").GetString()!),
                    note.GetAttributeValue<string>("filename") ?? "",
                    root.GetProperty("customerName").GetString() ?? "",
                    root.GetProperty("serviceName").GetString() ?? "",
                    root.GetProperty("amount").GetDecimal(),
                    root.GetProperty("currency").GetString() ?? "",
                    note.GetAttributeValue<DateTime>("createdon"),
                    root.GetProperty("status").GetString() ?? "created");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping malformed Presupuesto annotation {Id} during idempotency lookup", note.Id);
            }
        }
        return null;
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
        var itemId = json.RootElement.GetProperty("sharePointItemId").GetString()
            ?? throw new InvalidOperationException("SharePoint item reference is missing.");
        var (stream, _, fileName) = await _contactDocuments.DownloadAsync(
            ownerContactId, ContactDocumentCategory.Presupuesto, itemId, ct);
        await using (stream)
        using (var output = new MemoryStream())
        {
            await stream.CopyToAsync(output, ct);
            return (output.ToArray(), fileName ?? note.GetAttributeValue<string>("filename") ?? "Presupuesto.pdf");
        }
    }


    private async Task EnsureProviderFolderAsync(string folderName, CancellationToken ct)
    {
        // The configured SharePoint library already has a Contact root folder.
        // Keep provider archives under Contact/{CRM contact GUID}, not at library root.
        await EnsureFolderAsync("root/children", "Contact", ct);
        await EnsureFolderAsync($"root:/Contact:/children", folderName, ct);
    }

    private async Task EnsureFolderAsync(string collectionPath, string folderName, CancellationToken ct)
    {
        var drive = Required("SharePoint:DriveId");
        var url = $"https://graph.microsoft.com/v1.0/drives/{Uri.EscapeDataString(drive)}/{collectionPath}";
        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = folderName,
            ["folder"] = new { },
            ["@microsoft.graph.conflictBehavior"] = "fail"
        });
        using var response = await SendGraphAsync(HttpMethod.Post, url, Encoding.UTF8.GetBytes(payload), "application/json", ct);
        if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.Conflict) return;
        var body = await response.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException($"SharePoint folder '{folderName}' could not be prepared: {(int)response.StatusCode} {body}");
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

    private async Task DeleteFromSharePointAsync(string path)
    {
        // Rollback must not inherit request cancellation: the client may disconnect
        // after upload, but the orphan cleanup still needs a chance to complete.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var drive = Required("SharePoint:DriveId");
            var url = $"https://graph.microsoft.com/v1.0/drives/{Uri.EscapeDataString(drive)}/root:/{EncodePath(path)}";
            using var response = await SendGraphAsync(HttpMethod.Delete, url, null, null, cleanup.Token);
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound)
                _logger.LogError("SharePoint rollback returned HTTP {StatusCode} for {Path}", (int)response.StatusCode, path);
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

/// <summary>
/// Creates a self-contained, multi-page PDF bundle with three clearly separated
/// sections: commercial quote, warranty information and safe-use guide.
/// No platform-specific PDF or native Linux dependency is required.
/// </summary>
internal static class QuotePdf
{
    private sealed record PdfLine(string Text, int Size = 10, bool Bold = false);
    private static readonly System.Text.Encoding PdfEncoding = System.Text.Encoding.Latin1;

    public static byte[] Create(PresupuestoArchiveRequest r)
    {
        var sections = new List<List<PdfLine>>
        {
            BuildQuotePage(r),
            BuildWarrantyPage(r),
            BuildUsagePage(r)
        };
        return BuildPdf(Paginate(sections));
    }

    private static List<PdfLine> BuildQuotePage(PresupuestoArchiveRequest r)
    {
        var p = NewPage("PRESUPUESTO");
        Add(p, "Documento: " + Value(r.DocumentNumber));
        Add(p, "Fecha de emisión: " + (string.IsNullOrWhiteSpace(r.DateText) ? (r.DocumentDate ?? DateTime.UtcNow).ToString("dd/MM/yyyy") : r.DateText));
        Add(p, "Paquete: " + (string.Equals(r.PackageName, "completo", StringComparison.OrdinalIgnoreCase) ? "COMPLETO" : "INICIO"));
        Add(p, "");
        Add(p, "DATOS DEL PRESTADOR", 12, true);
        Add(p, "Empresa / profesional: " + Value(r.ProviderName));
        Add(p, "Identificación fiscal: " + Value(r.TaxId));
        Add(p, "Teléfono / WhatsApp: " + Value(r.ProviderPhone));
        Add(p, "Correo: " + Value(r.ProviderEmail));
        Add(p, "");
        Add(p, "DATOS DEL CLIENTE", 12, true);
        Add(p, "Nombre: " + Value(r.CustomerName));
        Add(p, "Correo: " + Value(r.CustomerEmail));
        Add(p, "Direccion del servicio: " + Value(r.Address));
        Add(p, "País: " + Value(r.Country));
        Add(p, "Oficio: " + Value(r.ServiceName));
        Add(p, "Fecha prevista de instalación / trabajo: " + Value(r.InstallationDate));
        Add(p, "");
        Add(p, "ALCANCE Y DETALLE ECONOMICO", 12, true);
        if (r.Services is { Count: > 0 })
        {
            foreach (var item in r.Services)
                Add(p, "- " + Value(item.Name) + ": " + Money(item.Price, r.Currency));
        }
        else
        {
            Add(p, Value(r.Description));
        }
        Add(p, "Mano de obra: " + Money(r.Labor, r.Currency));
        Add(p, "Materiales: " + Money(r.Materials, r.Currency));
        Add(p, "Descuento: -" + Money(r.Discount, r.Currency));
        Add(p, "TOTAL: " + Money(r.Amount, r.Currency), 15, true);
        Add(p, "Forma de pago acordada: " + Value(r.PaymentMethod));
        Add(p, "");
        Add(p, "El alcance, los importes y las fechas anteriores describen la oferta aceptada. Cualquier trabajo adicional o cambio de alcance requiere acuerdo previo del cliente y del prestador.");
        Add(p, "");
        Add(p, "ACEPTACION DEL PRESUPUESTO", 12, true);
        Add(p, "Firma del cliente: __________________________________   Fecha: ______________");
        Add(p, "Firma del prestador: ________________________________   Fecha: ______________");
        Add(p, "");
        Add(p, "Referencia normativa indicada para el pais: " + Value(r.CountryLaw));
        Add(p, Value(r.CountryDescription));
        return p;
    }

    private static List<PdfLine> BuildWarrantyPage(PresupuestoArchiveRequest r)
    {
        var p = NewPage("GARANTÍA DEL SERVICIO");
        Add(p, "Documento: " + Value(r.DocumentNumber));
        Add(p, "Prestador: " + Value(r.ProviderName));
        Add(p, "Cliente: " + Value(r.CustomerName));
        Add(p, "Servicio: " + Value(r.ServiceName));
        Add(p, "Direccion: " + Value(r.Address));
        Add(p, "");
        Add(p, "1. Objeto de la garantia", 12, true);
        Add(p, "La garantía se refiere a la correcta ejecución de los trabajos descritos en el Presupuesto y a los defectos directamente atribuibles a la mano de obra del prestador, dentro del alcance contratado.");
        Add(p, "");
        Add(p, "2. Cobertura y solicitud de revision", 12, true);
        Add(p, "Si el cliente detecta un defecto relacionado con el trabajo realizado, debe comunicarlo al prestador indicando el número de documento, la dirección del servicio y una descripción del problema. El prestador coordinará una revisión razonable y, cuando corresponda, la corrección del defecto.");
        Add(p, "");
        Add(p, "3. Limites y exclusiones", 12, true);
        Add(p, "Salvo que la ley aplicable disponga otra cosa, esta garantia no cubre danos por uso indebido, falta de mantenimiento, intervenciones de terceros no autorizadas, desgaste normal, accidentes, fuerza mayor ni fallos de instalaciones o equipos ajenos al trabajo contratado.");
        Add(p, "");
        Add(p, "4. Plazo y derechos legales", 12, true);
        Add(p, "El plazo concreto y cualquier condicion particular deben constar en el acuerdo escrito entre cliente y prestador. Si no se especifican, se aplicaran los plazos y remedios previstos por la normativa obligatoria del pais. Nada en este documento limita derechos irrenunciables del consumidor.");
        Add(p, "");
        Add(p, "Marco normativo indicado: " + Value(r.CountryLaw));
        Add(p, Value(r.CountryDescription));
        Add(p, "");
        Add(p, "Este texto es una plantilla informativa general. El prestador debe completar por escrito las condiciones particulares que correspondan al servicio y verificar la normativa local aplicable antes de entregar el documento.");
        return p;
    }

    private static List<PdfLine> BuildUsagePage(PresupuestoArchiveRequest r)
    {
        var p = NewPage("MANUAL DE USO Y CUIDADO");
        Add(p, "Documento: " + Value(r.DocumentNumber));
        Add(p, "Servicio / oficio: " + Value(r.ServiceName));
        Add(p, "Prestador: " + Value(r.ProviderName));
        Add(p, "Cliente: " + Value(r.CustomerName));
        Add(p, "");
        Add(p, "1. Antes de utilizar el servicio o instalacion", 12, true);
        Add(p, "Revise junto con el prestador el trabajo terminado, los controles y las instrucciones especificas del fabricante cuando existan. Solicite que le expliquen el funcionamiento, los limites de uso y el mantenimiento recomendado.");
        Add(p, "");
        Add(p, "2. Uso seguro", 12, true);
        Add(p, "Utilice la instalacion o el equipo solo para la finalidad prevista. No retire protecciones ni altere conexiones, componentes o ajustes. Mantenga a ninos y personas no autorizadas alejados de zonas tecnicas. No intente reparar por su cuenta instalaciones electricas, de gas, refrigeracion, agua a presion u otros sistemas que requieran personal cualificado.");
        Add(p, "");
        Add(p, "3. Mantenimiento", 12, true);
        Add(p, "Siga las instrucciones del fabricante y las recomendaciones especificas entregadas por el prestador. Mantenga el area limpia y ventilada cuando corresponda. Conserve facturas, este documento, manuales del fabricante y comprobantes de mantenimiento.");
        Add(p, "");
        Add(p, "4. Si observa una anomalia", 12, true);
        Add(p, "Si detecta olor a gas, humo, chispas, sobrecalentamiento, fugas, ruidos anormales o cualquier riesgo, deje de utilizar el equipo si puede hacerlo sin peligro, aisle la zona y contacte con un profesional cualificado o con los servicios de emergencia cuando exista riesgo inmediato.");
        Add(p, "");
        Add(p, "5. Contacto de asistencia", 12, true);
        Add(p, "Empresa / profesional: " + Value(r.ProviderName));
        Add(p, "Telefono / WhatsApp: " + Value(r.ProviderPhone));
        Add(p, "Correo: " + Value(r.ProviderEmail));
        Add(p, "");
        Add(p, "Este manual contiene recomendaciones generales. Las instrucciones especificas del equipo, fabricante, instalacion y oficio prevalecen cuando sean mas exigentes. Solicite al prestador cualquier instruccion particular que no figure aqui.");
        return p;
    }

    private static List<PdfLine> NewPage(string title) =>
        new() { new PdfLine("SERVICEAPP", 9, true), new PdfLine(title, 18, true), new PdfLine(new string('-', 76), 9) };

    private static void Add(List<PdfLine> page, string text, int size = 10, bool bold = false)
    {
        if (string.IsNullOrWhiteSpace(text)) { page.Add(new PdfLine("")); return; }
        const int max = 88;
        var remaining = text.Trim();
        while (remaining.Length > max)
        {
            var split = remaining.LastIndexOf(' ', max);
            if (split < 1) split = max;
            page.Add(new PdfLine(remaining[..split], size, bold));
            remaining = remaining[(split + 1)..].TrimStart();
        }
        page.Add(new PdfLine(remaining, size, bold));
    }

    private static string Value(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "No indicado" : value.Trim();

    private static string Money(decimal amount, string currency) =>
        amount.ToString("N2", System.Globalization.CultureInfo.InvariantCulture) + " " + Value(currency).ToUpperInvariant();

    private static IReadOnlyList<List<PdfLine>> Paginate(IReadOnlyList<List<PdfLine>> sections)
    {
        const int firstLineY = 790;
        const int bottomMargin = 48;
        var pages = new List<List<PdfLine>>();
        foreach (var section in sections)
        {
            var page = new List<PdfLine>();
            var y = firstLineY;
            foreach (var line in section)
            {
                var advance = line.Size >= 15 ? 30 : line.Size >= 12 ? 22 : 16;
                if (y < bottomMargin + advance)
                {
                    pages.Add(page);
                    page = new List<PdfLine> { new PdfLine("SERVICEAPP - CONTINUACION", 9, true) };
                    y = firstLineY - 16;
                }
                page.Add(line);
                y -= advance;
            }
            if (page.Count > 0) pages.Add(page);
        }
        return pages;
    }

    private static byte[] BuildPdf(IReadOnlyList<List<PdfLine>> pages)
    {
        var objects = new List<byte[]>();
        objects.Add(PdfEncoding.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"));
        var pageIds = Enumerable.Range(0, pages.Count).Select(i => 3 + i * 2).ToArray();
        objects.Add(PdfEncoding.GetBytes("<< /Type /Pages /Kids [" +
            string.Join(" ", pageIds.Select(id => $"{id} 0 R")) + $"] /Count {pages.Count} >>"));
        foreach (var page in pages)
        {
            var stream = new StringBuilder("BT ");
            var y = 790;
            foreach (var line in page)
            {
                var font = line.Bold ? "F2" : "F1";
                stream.Append($"/{font} {line.Size} Tf 50 {y} Td ({Escape(line.Text)}) Tj 0 0 Td ");
                y -= line.Size >= 15 ? 30 : line.Size >= 12 ? 22 : 16;
            }
            stream.Append("ET");
            var content = PdfEncoding.GetBytes(stream.ToString());
            var pageId = objects.Count + 1;
            var contentId = pageId + 1;
            objects.Add(PdfEncoding.GetBytes(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] " +
                $"/Resources << /Font << /F1 {3 + pages.Count * 2} 0 R /F2 {4 + pages.Count * 2} 0 R >> >> /Contents {contentId} 0 R >>"));
            objects.Add(Join(PdfEncoding.GetBytes($"<< /Length {content.Length} >>\nstream\n"),
                content, PdfEncoding.GetBytes("\nendstream")));
        }
        objects.Add(PdfEncoding.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));
        objects.Add(PdfEncoding.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"));

        using var ms = new MemoryStream();
        void Write(string value) => ms.Write(PdfEncoding.GetBytes(value));
        Write("%PDF-1.4\n%ServiceApp Presupuesto bundle\n");
        var offsets = new List<long> { 0 };
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            Write($"{i + 1} 0 obj\n");
            ms.Write(objects[i]);
            Write("\nendobj\n");
        }
        var xref = ms.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) Write($"{offset:0000000000} 00000 n \n");
        Write($"trailer << /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF");
        return ms.ToArray();
    }

    private static string Escape(string value)
    {
        var safe = new string((value ?? "").Select(c => c switch
        {
            '\u2013' or '\u2014' => '-',
            '\u2018' or '\u2019' => '\'',
            '\u201C' or '\u201D' => '"',
            '\u2022' => '-',
            _ => c
        }).Where(c => c <= 255 && c != '\r' && c != '\n').ToArray());
        return safe.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
    }

    private static byte[] Join(params byte[][] arrays)
    {
        using var ms = new MemoryStream();
        foreach (var array in arrays) ms.Write(array);
        return ms.ToArray();
    }
}
