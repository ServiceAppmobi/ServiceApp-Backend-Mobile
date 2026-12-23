using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Crm.Sdk.Messages;

var results = new List<object>();
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };

void Record(string name, string status, string detail) =>
    results.Add(new { test = name, status, detail });

async Task Run(string name, Func<Task<string>> action)
{
    try { Record(name, "PASS", await action()); }
    catch (Exception ex)
    {
        var detail = ex.Message.StartsWith("SAFE:", StringComparison.Ordinal)
            ? ex.Message.Substring(5, Math.Min(ex.Message.Length - 5, 240))
            : ex.GetType().Name;
        Record(name, "FAIL", detail);
    }
}

async Task<string> SqlCheck(string key)
{
    var cs = Environment.GetEnvironmentVariable(key);
    if (string.IsNullOrWhiteSpace(cs)) throw new InvalidOperationException("missing");
    await using var connection = new SqlConnection(cs);
    await connection.OpenAsync();
    await using var command = new SqlCommand("SELECT DB_NAME()", connection);
    var db = (string?)await command.ExecuteScalarAsync();
    return $"Authenticated SQL query succeeded; database={db ?? "unknown"}";
}

await Run("sql_default_connection", () => SqlCheck("ConnectionStrings__DefaultConnection"));
await Run("sql_serviceapp_connection", () => SqlCheck("ConnectionStrings__ServiceApp"));

var crmSiteHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var crmCs = Environment.GetEnvironmentVariable("ConnectionStrings__CrmConnection");
if (string.IsNullOrWhiteSpace(crmCs))
    Record("dataverse_whoami", "BLOCKED", "CRM connection string missing");
else
{
    await Run("dataverse_whoami", async () =>
    {
        ServiceClient client;
        try { client = new ServiceClient(crmCs); }
        catch (Exception ex)
        {
            var safeMessage = (ex.Message ?? "").Replace(crmCs, "[REDACTED]", StringComparison.Ordinal);
            throw new InvalidOperationException("SAFE: Dataverse constructor " + ex.GetType().Name + "; " + safeMessage);
        }
        using var clientScope = client;
        if (!client.IsReady)
        {
            var diagnostic = (client.LastError ?? "No provider error detail").Replace(crmCs, "[REDACTED]", StringComparison.Ordinal);
            throw new InvalidOperationException("SAFE: Dataverse client not ready; " + diagnostic);
        }
        var who = (WhoAmIResponse)client.Execute(new WhoAmIRequest());
        var query = new QueryExpression("sharepointsite")
        {
            ColumnSet = new ColumnSet("absoluteurl", "name"),
            TopCount = 50
        };
        var sites = client.RetrieveMultiple(query).Entities;
        foreach (var entity in sites)
        {
            var absoluteUrl = entity.GetAttributeValue<string>("absoluteurl");
            if (Uri.TryCreate(absoluteUrl, UriKind.Absolute, out var siteUri))
                crmSiteHosts.Add(siteUri.Host);
        }
        Record("dataverse_sharepointsite_read", sites.Count > 0 ? "PASS" : "BLOCKED",
            $"Authenticated SharePoint site metadata query; rows={sites.Count}; hosts={crmSiteHosts.Count}");
        return $"Dataverse WhoAmI succeeded; organization user ID returned ({who.UserId != Guid.Empty})";
    });
}

async Task<string> GetClientCredentialsToken(string tenant, string client, string secret, string scope)
{
    var tokenUrl = $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token";
    using var response = await http.PostAsync(tokenUrl, new FormUrlEncodedContent(new Dictionary<string,string>
    {
        ["client_id"] = client, ["client_secret"] = secret,
        ["scope"] = scope, ["grant_type"] = "client_credentials"
    }));
    var body = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
    {
        string errorCode = "unknown";
        string aadsts = "none";
        try
        {
            using var error = JsonDocument.Parse(body);
            errorCode = error.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "unknown" : "unknown";
            if (error.RootElement.TryGetProperty("error_description", out var desc))
                aadsts = desc.GetString()?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(p => p.StartsWith("AADSTS", StringComparison.OrdinalIgnoreCase)) ?? "none";
        }
        catch { }
        throw new HttpRequestException($"SAFE: OAuth HTTP {(int)response.StatusCode}; code={errorCode}; aadsts={aadsts}");
    }
    using var json = JsonDocument.Parse(body);
    return json.RootElement.GetProperty("access_token").GetString()!;
}

var tenantId = Environment.GetEnvironmentVariable("SharePoint__TenantId");
if (!string.IsNullOrWhiteSpace(crmCs))
{
    await Run("dataverse_direct_oauth_and_whoami", async () =>
    {
        var parts = crmCs.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
        var crmUrl = parts.TryGetValue("Url", out var url) ? url.TrimEnd('/') : "";
        var crmClientId = parts.TryGetValue("ClientId", out var id) ? id : "";
        var crmClientSecret = parts.TryGetValue("ClientSecret", out var secret) ? secret : "";
        if (!Uri.TryCreate(crmUrl, UriKind.Absolute, out var crmUri) ||
            string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(crmClientId) ||
            string.IsNullOrWhiteSpace(crmClientSecret))
            throw new InvalidOperationException("SAFE: CRM URL, tenant, client ID or secret missing");
        var crmBase = crmUri.GetLeftPart(UriPartial.Authority);
        var token = await GetClientCredentialsToken(tenantId, crmClientId, crmClientSecret, crmBase + "/.default");
        using var request = new HttpRequestMessage(HttpMethod.Get, crmBase + "/api/data/v9.2/WhoAmI");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("OData-Version", "4.0");
        request.Headers.Add("OData-MaxVersion", "4.0");
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            string code = "unknown";
            try { using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()); code = error.RootElement.GetProperty("error").GetProperty("code").GetString() ?? "unknown"; } catch { }
            throw new HttpRequestException($"SAFE: Dataverse API HTTP {(int)response.StatusCode}; code={code}");
        }
        using var who = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var sitesRequest = new HttpRequestMessage(HttpMethod.Get, crmBase + "/api/data/v9.2/sharepointsites?$select=absoluteurl,name");
        sitesRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        sitesRequest.Headers.Add("OData-Version", "4.0");
        sitesRequest.Headers.Add("OData-MaxVersion", "4.0");
        using var sitesResponse = await http.SendAsync(sitesRequest);
        if (sitesResponse.IsSuccessStatusCode)
        {
            using var sitesJson = JsonDocument.Parse(await sitesResponse.Content.ReadAsStringAsync());
            if (sitesJson.RootElement.TryGetProperty("value", out var values))
                foreach (var site in values.EnumerateArray())
                    if (site.TryGetProperty("absoluteurl", out var absolute) &&
                        Uri.TryCreate(absolute.GetString(), UriKind.Absolute, out var siteUri))
                        crmSiteHosts.Add(siteUri.Host);
            Record("dataverse_sharepointsite_read", "PASS", $"CRM SharePoint site metadata read; hosts={crmSiteHosts.Count}");
        }
        else
        {
            string code = "unknown";
            try { using var error = JsonDocument.Parse(await sitesResponse.Content.ReadAsStringAsync()); code = error.RootElement.GetProperty("error").GetProperty("code").GetString() ?? "unknown"; } catch { }
            Record("dataverse_sharepointsite_read", "FAIL", $"Dataverse sites query HTTP {(int)sitesResponse.StatusCode}; code={code}");
        }
        return "Direct Dataverse client-credentials OAuth and WhoAmI succeeded";
    });
}
else Record("dataverse_direct_oauth_and_whoami", "BLOCKED", "CRM connection string missing");

var graphClient = Environment.GetEnvironmentVariable("SharePoint__ClientId");
var graphSecret = Environment.GetEnvironmentVariable("SharePoint__ClientSecret");
var driveId = Environment.GetEnvironmentVariable("SharePoint__DriveId");
string? graphToken = null;
string? graphDriveHost = null;
await Run("sharepoint_graph_app_only_token", async () =>
{
    if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(graphClient) || string.IsNullOrWhiteSpace(graphSecret))
        throw new InvalidOperationException("Graph app credentials missing");
    graphToken = await GetClientCredentialsToken(tenantId, graphClient, graphSecret, "https://graph.microsoft.com/.default");
    var graphJwt = new JwtSecurityTokenHandler().ReadJwtToken(graphToken);
    var appRoles = graphJwt.Claims.Where(c => c.Type == "roles").Select(c => c.Value).ToArray();
    return "Microsoft Graph app-only token acquired; roles=" + string.Join(",", appRoles);
});
if (graphToken is not null)
{
    await Run("sharepoint_configured_drive_read", async () =>
    {
        if (string.IsNullOrWhiteSpace(driveId)) throw new InvalidOperationException("Drive ID missing");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://graph.microsoft.com/v1.0/drives/{Uri.EscapeDataString(driveId)}?$select=id,name,webUrl,driveType");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", graphToken);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            string graphCode = "unknown";
            try
            {
                using var errorJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                graphCode = errorJson.RootElement.GetProperty("error").GetProperty("code").GetString() ?? "unknown";
            }
            catch { }
            throw new HttpRequestException($"SAFE: Graph HTTP {(int)response.StatusCode}; code={graphCode}");
        }
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var webUrl = root.TryGetProperty("webUrl", out var w) ? w.GetString() : null;
        graphDriveHost = Uri.TryCreate(webUrl, UriKind.Absolute, out var u) ? u.Host : null;
        return $"Configured drive resolved; name={root.GetProperty("name").GetString()}; host={graphDriveHost ?? "unknown"}";
    });
}
else Record("sharepoint_configured_drive_read", "BLOCKED", "App-only token unavailable");
if (graphDriveHost is not null)
{
    var match = crmSiteHosts.Contains(graphDriveHost);
    Record("sharepoint_crm_site_drive_match", match ? "PASS" : "BLOCKED",
        match ? "Configured drive host matches CRM sharepointsite metadata" :
        $"Configured drive host does not match CRM sharepointsite hosts; crmSiteHosts={crmSiteHosts.Count}");
}
else Record("sharepoint_crm_site_drive_match", "BLOCKED", "Graph drive metadata unavailable");

await Run("firebase_service_account_oauth", async () =>
{
    var raw = Environment.GetEnvironmentVariable("Firebase__ServiceAccountJson");
    if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("Firebase service account missing");
    using var json = JsonDocument.Parse(raw);
    var root = json.RootElement;
    var email = root.GetProperty("client_email").GetString()!;
    var privateKey = root.GetProperty("private_key").GetString()!;
    var tokenUri = root.TryGetProperty("token_uri", out var tu) ? tu.GetString()! : "https://oauth2.googleapis.com/token";
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    using var rsa = RSA.Create();
    rsa.ImportFromPem(privateKey);
    var jwt = new JwtSecurityToken(email, tokenUri,
        new[] { new System.Security.Claims.Claim("scope", "https://www.googleapis.com/auth/firebase.messaging") },
        DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(50),
        new SigningCredentials(new RsaSecurityKey(rsa), SecurityAlgorithms.RsaSha256));
    jwt.Payload["iat"] = now;
    jwt.Payload["scope"] = "https://www.googleapis.com/auth/firebase.messaging";
    var assertion = new JwtSecurityTokenHandler().WriteToken(jwt);
    using var response = await http.PostAsync(tokenUri, new FormUrlEncodedContent(new Dictionary<string,string>
    {
        ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = assertion
    }));
    if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Google OAuth status {(int)response.StatusCode}");
    using var tokenJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return $"Firebase service account OAuth succeeded; access token received; project={root.GetProperty("project_id").GetString()}";
});

await Run("twilio_account_read_only", async () =>
{
    var sid = Environment.GetEnvironmentVariable("Integrations__Twilio__AccountSid");
    var token = Environment.GetEnvironmentVariable("Integrations__Twilio__AuthToken");
    if (string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Twilio credentials missing");
    var bytes = Encoding.ASCII.GetBytes($"{sid}:{token}");
    using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.twilio.com/2010-04-01/Accounts/{sid}.json");
    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(bytes));
    using var response = await http.SendAsync(request);
    if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Twilio status {(int)response.StatusCode}");
    return "Twilio account authenticated; read-only account metadata request succeeded";
});

await Run("gemini_models_read_only", async () =>
{
    var key = Environment.GetEnvironmentVariable("Integrations_Gemini_ApiKey") ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
    if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Gemini API key missing");
    using var response = await http.GetAsync($"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(key)}");
    if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Gemini status {(int)response.StatusCode}");
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var count = json.RootElement.TryGetProperty("models", out var models) ? models.GetArrayLength() : 0;
    return $"Gemini API authenticated; {count} models visible";
});

await Run("apple_jwks_endpoint", async () =>
{
    using var response = await http.GetAsync("https://appleid.apple.com/auth/keys");
    if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Apple JWKS status {(int)response.StatusCode}");
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var count = json.RootElement.GetProperty("keys").GetArrayLength();
    return $"Apple signing-key endpoint reachable; {count} public keys; no user token validated";
});

var stripeKey = Environment.GetEnvironmentVariable("AppSettings__StripeSecretKey") ?? "";
Record("stripe_test_mode_credentials", stripeKey.StartsWith("sk_test_", StringComparison.Ordinal) ? "READY" : "BLOCKED",
    stripeKey.StartsWith("sk_test_", StringComparison.Ordinal) ? "Test-mode key detected; no payment operation executed" : "Only non-test Stripe credential configured; no Stripe API calls made");
Record("google_identity_token_validation", "BLOCKED", "Requires a real provider-issued test ID token and configured audience");
Record("apple_identity_token_validation", "BLOCKED", "Requires a real provider-issued test ID token and configured audience");
Record("firebase_push_delivery", "BLOCKED", "Requires a dedicated synthetic FCM registration token; OAuth check does not send push");
Record("sms_delivery", "BLOCKED", "No approved test recipient; no SMS sent");
Record("gemini_twilio_call_e2e", "BLOCKED", "Requires an approved test call endpoint and consent");
Record("audio_recording_archive", "BLOCKED", "Audio recording source and caller-consent/retention policy are not implemented/approved");

var summary = new
{
    generatedAtUtc = DateTimeOffset.UtcNow,
    environment = "isolated-one-off-task",
    productionWrites = false,
    livePayments = false,
    smsSent = false,
    pushSent = false,
    results
};
Console.WriteLine(JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
