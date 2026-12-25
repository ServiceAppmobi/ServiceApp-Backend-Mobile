using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Infrastructure.SharePoint;

public enum ContactDocumentCategory
{
    FileManager,
    Presupuesto,
    AiReceptionist
}

public sealed record ContactDocumentItem(
    string Id, string Name, string Url, DateTimeOffset? LastModified, long? Size, string ContentType);

public interface IContactDocumentService
{
    Task<IReadOnlyList<ContactDocumentItem>> ListAsync(Guid contactId, ContactDocumentCategory category, CancellationToken ct);
    Task<ContactDocumentItem> UploadAsync(Guid contactId, ContactDocumentCategory category, string fileName, string contentType, Stream content, long length, CancellationToken ct);
    Task<(Stream Content, string ContentType, string FileName)> DownloadAsync(Guid contactId, ContactDocumentCategory category, string itemId, CancellationToken ct);
    Task DeleteAsync(Guid contactId, ContactDocumentCategory category, string itemId, CancellationToken ct);
    Task EnsureContactFoldersAsync(Guid contactId, CancellationToken ct);
}

public sealed class ContactDocumentService : IContactDocumentService
{
    private const string GraphBase = "https://graph.microsoft.com/v1.0";
    private const long MaxUploadBytes = 25 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ICrmClientFactory _crm;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpFactory;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string _accessToken;
    private DateTimeOffset _tokenExpiresUtc;

    public ContactDocumentService(ICrmClientFactory crm, IConfiguration configuration, IHttpClientFactory httpFactory)
    {
        _crm = crm;
        _configuration = configuration;
        _httpFactory = httpFactory;
    }

    public static string CategoryFolder(ContactDocumentCategory category) => category switch
    {
        ContactDocumentCategory.FileManager => "File Manager",
        ContactDocumentCategory.Presupuesto => "Presupuesto",
        ContactDocumentCategory.AiReceptionist => "AI Receptionist",
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    public static bool IsAllowedFile(ContactDocumentCategory category, string fileName, string contentType)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return category switch
        {
            ContactDocumentCategory.Presupuesto => ext == ".pdf" &&
                string.Equals(contentType, "application/pdf", StringComparison.OrdinalIgnoreCase),
            ContactDocumentCategory.AiReceptionist => ext switch
            {
                ".mp3" or ".wav" or ".m4a" or ".mp4" or ".aac" or ".ogg" or ".webm" =>
                    contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(contentType, "video/mp4", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase),
                ".txt" or ".vtt" or ".srt" or ".json" =>
                    contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase),
                _ => false
            },
            ContactDocumentCategory.FileManager => ext.Length > 0 &&
                !new[] { ".exe", ".dll", ".bat", ".cmd", ".com", ".msi", ".ps1", ".sh", ".js", ".html", ".htm" }.Contains(ext),
            _ => false
        };
    }


    public static string ContactFolderName(Guid contactId) => $"Contact-{contactId:N}";

    public async Task EnsureContactFoldersAsync(Guid contactId, CancellationToken ct)
    {
        if (contactId == Guid.Empty) throw new ArgumentException("A valid CRM contact ID is required.", nameof(contactId));

        var crm = _crm.CreateOrganizationService();
        var contact = crm.Retrieve("contact", contactId, new ColumnSet("contactid", "firstname", "lastname", "middlename"));
        var existingQuery = new QueryExpression("sharepointdocumentlocation")
        {
            ColumnSet = new ColumnSet("sharepointdocumentlocationid", "relativeurl", "parentsiteorlocation", "regardingobjectid", "statecode"),
            TopCount = 10,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        existingQuery.Criteria.AddCondition("regardingobjectid", ConditionOperator.Equal, contactId);
        existingQuery.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        var existing = crm.RetrieveMultiple(existingQuery).Entities;
        if (existing.Count > 1)
            throw new InvalidOperationException("Multiple active CRM SharePoint document locations exist for this contact.");

        Entity contactLocation;
        if (existing.Count == 1)
        {
            contactLocation = existing[0];
        }
        else
        {
            var site = ResolveDefaultSharePointSite(crm);
            var contactsRoot = await EnsureContactsRootAsync(crm, site, ct);
            var folderName = ContactFolderName(contactId);
            var parentFolderId = await ResolveFolderByPathAsync("Contacts", ct);
            var contactFolderId = await EnsureChildFolderAsync(parentFolderId, folderName, ct);
            var displayName = string.Join(" ", new[]
            {
                contact.GetAttributeValue<string>("firstname"),
                contact.GetAttributeValue<string>("lastname")
            }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();
            var location = new Entity("sharepointdocumentlocation")
            {
                ["name"] = string.IsNullOrWhiteSpace(displayName) ? folderName : displayName,
                ["relativeurl"] = folderName,
                ["parentsiteorlocation"] = new EntityReference("sharepointdocumentlocation", contactsRoot.Id),
                ["regardingobjectid"] = new EntityReference("contact", contactId)
            };
            try
            {
                var locationId = crm.Create(location);
                contactLocation = new Entity("sharepointdocumentlocation", locationId)
                {
                    ["relativeurl"] = folderName,
                    ["parentsiteorlocation"] = new EntityReference("sharepointdocumentlocation", contactsRoot.Id)
                };
            }
            catch
            {
                // Another API instance may have created the CRM location concurrently.
                var retry = crm.RetrieveMultiple(existingQuery).Entities;
                if (retry.Count != 1) throw;
                contactLocation = retry[0];
            }
        }

        var pathSegments = new List<string>();
        var current = contactLocation;
        var seen = new HashSet<Guid>();
        for (var depth = 0; depth < 20; depth++)
        {
            if (!seen.Add(current.Id)) throw new InvalidOperationException("A cycle was found in the CRM SharePoint location hierarchy.");
            var relative = current.GetAttributeValue<string>("relativeurl");
            if (!string.IsNullOrWhiteSpace(relative)) pathSegments.Insert(0, ValidatePathSegment(relative));
            var parent = current.GetAttributeValue<EntityReference>("parentsiteorlocation");
            if (parent == null) throw new InvalidOperationException("CRM SharePoint contact location has no parent site or document location.");
            if (string.Equals(parent.LogicalName, "sharepointsite", StringComparison.OrdinalIgnoreCase))
            {
                var parentSite = crm.Retrieve("sharepointsite", parent.Id, new ColumnSet("absoluteurl", "name", "isdefault", "statecode"));
                await EnsureDriveMatchesCrmSiteAsync(parentSite, ct);
                break;
            }
            if (!string.Equals(parent.LogicalName, "sharepointdocumentlocation", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("CRM SharePoint contact location has an unsupported parent type.");
            current = crm.Retrieve("sharepointdocumentlocation", parent.Id, new ColumnSet("relativeurl", "parentsiteorlocation"));
            if (depth == 19) throw new InvalidOperationException("CRM SharePoint location hierarchy exceeds the supported depth.");
        }
        if (pathSegments.Count == 0) throw new InvalidOperationException("CRM SharePoint contact folder path is empty.");

        var contactFolder = await ResolveFolderByPathAsync(string.Join("/", pathSegments), ct);
        foreach (var category in Enum.GetValues<ContactDocumentCategory>())
            await EnsureChildFolderAsync(contactFolder, CategoryFolder(category), ct);
    }

    private static Entity ResolveDefaultSharePointSite(IOrganizationService crm)
    {
        var query = new QueryExpression("sharepointsite")
        {
            ColumnSet = new ColumnSet("sharepointsiteid", "name", "absoluteurl", "isdefault", "statecode"),
            TopCount = 20,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        var sites = crm.RetrieveMultiple(query).Entities;
        var defaults = sites.Where(x => x.GetAttributeValue<bool>("isdefault")).ToList();
        if (defaults.Count == 1) return defaults[0];
        if (defaults.Count > 1) throw new InvalidOperationException("CRM has multiple default SharePoint sites; provisioning is ambiguous.");
        if (sites.Count == 1) return sites[0];
        throw new InvalidOperationException("CRM does not identify one unambiguous active default SharePoint site.");
    }

    private async Task<Entity> EnsureContactsRootAsync(IOrganizationService crm, Entity site, CancellationToken ct)
    {
        await EnsureDriveMatchesCrmSiteAsync(site, ct);
        var query = new QueryExpression("sharepointdocumentlocation")
        {
            ColumnSet = new ColumnSet("sharepointdocumentlocationid", "relativeurl", "parentsiteorlocation", "statecode"),
            TopCount = 10,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("relativeurl", ConditionOperator.Equal, "Contacts");
        query.Criteria.AddCondition("parentsiteorlocation", ConditionOperator.Equal, site.Id);
        query.Criteria.AddCondition("regardingobjectid", ConditionOperator.Null);
        query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        var locations = crm.RetrieveMultiple(query).Entities;
        if (locations.Count > 1) throw new InvalidOperationException("CRM has multiple Contacts root document locations.");
        if (locations.Count == 1)
        {
            await EnsureChildFolderAsync("root", "Contacts", ct);
            return locations[0];
        }

        await EnsureChildFolderAsync("root", "Contacts", ct);
        var root = new Entity("sharepointdocumentlocation")
        {
            ["name"] = "Contacts",
            ["relativeurl"] = "Contacts",
            ["parentsiteorlocation"] = new EntityReference("sharepointsite", site.Id)
        };
        var id = crm.Create(root);
        return new Entity("sharepointdocumentlocation", id)
        {
            ["relativeurl"] = "Contacts",
            ["parentsiteorlocation"] = new EntityReference("sharepointsite", site.Id)
        };
    }


    private async Task EnsureDriveMatchesCrmSiteAsync(Entity site, CancellationToken ct)
    {
        var siteUrl = site.GetAttributeValue<string>("absoluteurl");
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var crmSiteUri) ||
            (crmSiteUri.Scheme != Uri.UriSchemeHttps && crmSiteUri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException("The selected CRM SharePoint site has no valid absolute URL.");

        var rootJson = await SendGraphAsync(HttpMethod.Get,
            $"/drives/{DriveId}/root?$select=id,name,webUrl,folder", null, ct);
        using var root = JsonDocument.Parse(rootJson);
        var driveUrl = GetString(root.RootElement, "webUrl");
        if (!Uri.TryCreate(driveUrl, UriKind.Absolute, out var driveUri))
            throw new InvalidOperationException("The configured SharePoint drive has no valid root URL.");

        var sitePath = Uri.UnescapeDataString(crmSiteUri.AbsolutePath).TrimEnd('/');
        var drivePath = Uri.UnescapeDataString(driveUri.AbsolutePath).TrimEnd('/');
        var sameSite = string.Equals(crmSiteUri.Host, driveUri.Host, StringComparison.OrdinalIgnoreCase) &&
            (drivePath.Equals(sitePath, StringComparison.OrdinalIgnoreCase) ||
             drivePath.StartsWith(sitePath + "/", StringComparison.OrdinalIgnoreCase));
        if (!sameSite)
            throw new InvalidOperationException("The configured SharePoint drive does not belong to the CRM default SharePoint site; refusing to create contact folders in a different site.");
    }

    private async Task<string> EnsureChildFolderAsync(string parentId, string name, CancellationToken ct)
    {
        var existing = parentId == "root"
            ? await FindRootChildFolderAsync(name, ct)
            : await FindChildFolderAsync(parentId, name, ct);
        if (!string.IsNullOrWhiteSpace(existing)) return existing;

        var endpoint = parentId == "root"
            ? $"/drives/{DriveId}/root/children"
            : $"/drives/{DriveId}/items/{parentId}/children";
        var payload = JsonSerializer.Serialize(new { name, folder = new { }, conflictBehavior = "fail" }, JsonOptions);
        try
        {
            var created = await SendGraphAsync(HttpMethod.Post, endpoint, payload, ct);
            using var json = JsonDocument.Parse(created);
            return GetString(json.RootElement, "id") ?? throw new InvalidOperationException("SharePoint did not return the created folder ID.");
        }
        catch (HttpRequestException)
        {
            // Idempotent retry for concurrent provisioning requests: accept only the exact expected child.
            existing = parentId == "root"
                ? await FindRootChildFolderAsync(name, ct)
                : await FindChildFolderAsync(parentId, name, ct);
            if (!string.IsNullOrWhiteSpace(existing)) return existing;
            throw;
        }
    }

    private async Task<string> FindRootChildFolderAsync(string name, CancellationToken ct)
    {
        var json = await SendGraphAsync(HttpMethod.Get, $"/drives/{DriveId}/root/children?$select=id,name,folder", null, ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("value", out var items)) return null;
        foreach (var item in items.EnumerateArray())
            if (item.TryGetProperty("folder", out _) &&
                string.Equals(GetString(item, "name"), name, StringComparison.OrdinalIgnoreCase))
                return GetString(item, "id");
        return null;
    }

    public async Task<IReadOnlyList<ContactDocumentItem>> ListAsync(Guid contactId, ContactDocumentCategory category, CancellationToken ct)
    {
        var folder = await ResolveCategoryFolderAsync(contactId, category, create: false, ct);
        if (folder == null) return Array.Empty<ContactDocumentItem>();
        var results = new List<ContactDocumentItem>();
        string next = $"/drives/{DriveId}/items/{folder}/children?$select=id,name,webUrl,lastModifiedDateTime,size,file&$top=200";
        while (!string.IsNullOrWhiteSpace(next))
        {
            var json = await SendGraphAsync(HttpMethod.Get, next, null, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("value", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("file", out var file)) continue;
                    var name = GetString(item, "name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var mime = GetString(file, "mimeType") ?? "application/octet-stream";
                    if (!IsAllowedFile(category, name, mime)) continue;
                    results.Add(new ContactDocumentItem(
                        GetString(item, "id") ?? string.Empty,
                        name,
                        GetString(item, "id") ?? string.Empty,
                        GetDate(item, "lastModifiedDateTime"),
                        item.TryGetProperty("size", out var size) && size.TryGetInt64(out var length) ? length : null,
                        mime));
                }
            }
            next = GetString(doc.RootElement, "@odata.nextLink");
        }
        return results;
    }

    public async Task<ContactDocumentItem> UploadAsync(Guid contactId, ContactDocumentCategory category, string fileName, string contentType, Stream content, long length, CancellationToken ct)
    {
        ValidateFileName(fileName);
        if (length <= 0 || length > MaxUploadBytes) throw new ArgumentOutOfRangeException(nameof(length), "File size must be between 1 byte and 25 MB.");
        if (!IsAllowedFile(category, fileName, contentType ?? "application/octet-stream"))
            throw new InvalidDataException("This file type is not permitted for the selected document category.");

        var folder = await ResolveCategoryFolderAsync(contactId, category, create: true, ct)
            ?? throw new InvalidOperationException("The CRM contact document folder could not be resolved.");
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{GraphBase}/drives/{DriveId}/items/{folder}:/{Uri.EscapeDataString(fileName)}:/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(ct));
        request.Content = new StreamContent(content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        using var response = await _httpFactory.CreateClient("SharePointGraph").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);
        var payload = await response.Content.ReadAsStringAsync(ct);
        using var json = JsonDocument.Parse(payload);
        var root = json.RootElement;
        return new ContactDocumentItem(
            GetString(root, "id") ?? string.Empty,
            GetString(root, "name") ?? fileName,
            GetString(root, "id") ?? string.Empty,
            GetDate(root, "lastModifiedDateTime"),
            root.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : length,
            contentType ?? "application/octet-stream");
    }

    public async Task<(Stream Content, string ContentType, string FileName)> DownloadAsync(Guid contactId, ContactDocumentCategory category, string itemId, CancellationToken ct)
    {
        ValidateItemId(itemId);
        var folder = await ResolveCategoryFolderAsync(contactId, category, create: false, ct);
        if (folder == null) throw new FileNotFoundException();
        var metadata = await SendGraphAsync(HttpMethod.Get, $"/drives/{DriveId}/items/{itemId}?$select=id,name,parentReference,file", null, ct);
        using var doc = JsonDocument.Parse(metadata);
        if (!IsDirectChild(doc.RootElement, folder)) throw new FileNotFoundException();
        var name = GetString(doc.RootElement, "name") ?? "download";
        var mime = doc.RootElement.TryGetProperty("file", out var file) ? GetString(file, "mimeType") ?? "application/octet-stream" : "application/octet-stream";
        if (!IsAllowedFile(category, name, mime) && category != ContactDocumentCategory.FileManager) throw new FileNotFoundException();
        var client = _httpFactory.CreateClient("SharePointGraph");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{GraphBase}/drives/{DriveId}/items/{itemId}/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(ct));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessAsync(response, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return (new MemoryStream(bytes), mime, name);
    }

    public async Task DeleteAsync(Guid contactId, ContactDocumentCategory category, string itemId, CancellationToken ct)
    {
        ValidateItemId(itemId);
        var folder = await ResolveCategoryFolderAsync(contactId, category, create: false, ct);
        if (folder == null) throw new FileNotFoundException();
        var metadata = await SendGraphAsync(HttpMethod.Get, $"/drives/{DriveId}/items/{itemId}?$select=id,parentReference", null, ct);
        using var doc = JsonDocument.Parse(metadata);
        if (!IsDirectChild(doc.RootElement, folder)) throw new FileNotFoundException();
        await SendGraphAsync(HttpMethod.Delete, $"/drives/{DriveId}/items/{itemId}", null, ct);
    }

    private string DriveId => RequiredSetting("SharePoint:DriveId", "SharePoint__DriveId");

    private string RequiredSetting(params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = _configuration[key];
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        throw new InvalidOperationException($"Required SharePoint configuration is missing: {keys[0]}.");
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && _tokenExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(2)) return _accessToken;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && _tokenExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(2)) return _accessToken;
            var tenant = RequiredSetting("SharePoint:TenantId", "SharePoint__TenantId");
            var clientId = RequiredSetting("SharePoint:ClientId", "SharePoint__ClientId");
            var secret = RequiredSetting("SharePoint:ClientSecret", "SharePoint__ClientSecret");
            var client = _httpFactory.CreateClient("SharePointGraph");
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = secret,
                ["scope"] = "https://graph.microsoft.com/.default",
                ["grant_type"] = "client_credentials"
            });
            using var response = await client.PostAsync($"https://login.microsoftonline.com/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/token", form, ct);
            await EnsureSuccessAsync(response, ct);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            _accessToken = GetString(json.RootElement, "access_token") ?? throw new InvalidOperationException("Microsoft identity did not return an access token.");
            _tokenExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(json.RootElement.GetProperty("expires_in").GetInt32());
            return _accessToken;
        }
        finally { _tokenLock.Release(); }
    }

    private async Task<string> ResolveCategoryFolderAsync(Guid contactId, ContactDocumentCategory category, bool create, CancellationToken ct)
    {
        if (contactId == Guid.Empty) throw new UnauthorizedAccessException("A CRM contact is required.");
        await EnsureContactFoldersAsync(contactId, ct);
        var crm = _crm.CreateOrganizationService();
        var query = new QueryExpression("sharepointdocumentlocation")
        {
            ColumnSet = new ColumnSet("sharepointdocumentlocationid", "relativeurl", "parentsiteorlocation", "regardingobjectid", "statecode"),
            TopCount = 10,
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("regardingobjectid", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        var locations = crm.RetrieveMultiple(query).Entities;
        if (locations.Count != 1)
            throw new InvalidOperationException(locations.Count == 0
                ? "No active CRM SharePoint document location exists for this contact."
                : "Multiple CRM SharePoint document locations exist for this contact; manual CRM mapping review is required.");

        var segments = new List<string>();
        var current = locations[0];
        var seen = new HashSet<Guid>();
        for (var depth = 0; depth < 20; depth++)
        {
            if (!seen.Add(current.Id)) throw new InvalidOperationException("A cycle was found in the CRM SharePoint location hierarchy.");
            var relative = current.GetAttributeValue<string>("relativeurl");
            if (!string.IsNullOrWhiteSpace(relative)) segments.Insert(0, ValidatePathSegment(relative));
            var parent = current.GetAttributeValue<EntityReference>("parentsiteorlocation");
            if (parent == null || !string.Equals(parent.LogicalName, "sharepointdocumentlocation", StringComparison.OrdinalIgnoreCase)) break;
            current = crm.Retrieve("sharepointdocumentlocation", parent.Id, new ColumnSet("relativeurl", "parentsiteorlocation"));
            if (depth == 19) throw new InvalidOperationException("CRM SharePoint location hierarchy exceeds the supported depth.");
        }
        if (segments.Count == 0) throw new InvalidOperationException("CRM SharePoint contact folder path is empty.");

        var parentFolderId = await ResolveFolderByPathAsync(string.Join("/", segments), ct);
        var categoryName = CategoryFolder(category);
        var categoryFolderId = await FindChildFolderAsync(parentFolderId, categoryName, ct);
        if (categoryFolderId != null) return categoryFolderId;
        if (!create) return null;

        var payload = JsonSerializer.Serialize(new { name = categoryName, folder = new { }, conflictBehavior = "fail" }, JsonOptions);
        var created = await SendGraphAsync(HttpMethod.Post, $"/drives/{DriveId}/items/{parentFolderId}/children", payload, ct);
        using var createdJson = JsonDocument.Parse(created);
        return GetString(createdJson.RootElement, "id") ?? throw new InvalidOperationException("SharePoint did not return the created category folder ID.");
    }

    private async Task<string> ResolveFolderByPathAsync(string path, CancellationToken ct)
    {
        var escaped = string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
        var json = await SendGraphAsync(HttpMethod.Get, $"/drives/{DriveId}/root:/{escaped}?$select=id,folder", null, ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("folder", out _)) throw new InvalidOperationException("CRM contact SharePoint location is not a folder.");
        return GetString(doc.RootElement, "id") ?? throw new InvalidOperationException("SharePoint contact folder has no item ID.");
    }

    private async Task<string> FindChildFolderAsync(string parentId, string name, CancellationToken ct)
    {
        var json = await SendGraphAsync(HttpMethod.Get, $"/drives/{DriveId}/items/{parentId}/children?$select=id,name,folder", null, ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("value", out var items)) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("folder", out _) &&
                string.Equals(GetString(item, "name"), name, StringComparison.OrdinalIgnoreCase))
                return GetString(item, "id");
        }
        return null;
    }

    private async Task<string> SendGraphAsync(HttpMethod method, string path, string body, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("SharePointGraph");
        var requestUri = Uri.TryCreate(path, UriKind.Absolute, out var absolute) ? absolute : new Uri(GraphBase + path);
        if (requestUri.Scheme != Uri.UriSchemeHttps || !string.Equals(requestUri.Host, "graph.microsoft.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SharePoint returned an invalid pagination URL.");
        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(ct));
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("The requested SharePoint item was not found.");
        await EnsureSuccessAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return "{}";
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        // Never leak provider response bodies: they may contain tenant, path, or policy details.
        throw new HttpRequestException($"SharePoint operation failed with HTTP {status}.", null, response.StatusCode);
    }

    private static bool IsDirectChild(JsonElement item, string expectedParentId)
    {
        return item.TryGetProperty("parentReference", out var parent) &&
            string.Equals(GetString(parent, "id"), expectedParentId, StringComparison.Ordinal);
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? GetDate(JsonElement element, string property) =>
        DateTimeOffset.TryParse(GetString(element, property), out var value) ? value : null;

    private static void ValidateFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
            throw new InvalidDataException("Invalid file name.");
    }

    private static string ValidatePathSegment(string value)
    {
        var segment = value.Trim();
        if (segment.Length == 0 || segment is "." or ".." || segment.Contains('/') || segment.Contains('\\') || segment.Contains(':'))
            throw new InvalidOperationException("CRM SharePoint location contains an unsafe path segment.");
        return segment;
    }

    private static void ValidateItemId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl))
            throw new ArgumentException("A valid SharePoint item ID is required.", nameof(id));
    }
}
