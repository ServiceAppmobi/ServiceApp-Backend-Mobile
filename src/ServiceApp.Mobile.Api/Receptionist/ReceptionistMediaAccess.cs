using System.Security.Cryptography;
using System.Text;

namespace RoyalApps.Areas.api.Receptionist;

public static class ReceptionistMediaAccess
{
    public static string AuthToken() => Environment.GetEnvironmentVariable("Integrations__Twilio__AuthToken")
        ?? Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN") ?? System.Configuration.ConfigurationManager.AppSettings["TwilioAuthToken"];

    public static bool HasEntitlement(ReceptionistTenantRecord tenant) => tenant != null
        && tenant.SubscriptionStatus == "active" && !tenant.PaymentFailed && tenant.PaidUntilUtc > DateTime.UtcNow
        && !string.Equals(tenant.PlanId, "free", StringComparison.OrdinalIgnoreCase) && tenant.MinutesLimit > tenant.MinutesUsed;

    public static string Issue(string tenant, string callSid, string secret)
    {
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(callSid) || string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Media credentials are missing.");
        var expires = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds();
        return expires + "." + Signature(tenant, callSid, expires, secret);
    }

    public static bool Verify(string tenant, string callSid, string token, string secret)
    {
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(callSid) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(secret)) return false;
        var parts = token.Split('.');
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (parts.Length != 2 || !long.TryParse(parts[0], out var expires) || expires < now || expires > now + 120) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(parts[1]), Encoding.UTF8.GetBytes(Signature(tenant, callSid, expires, secret)));
    }

    private static string Signature(string tenant, string callSid, long expires, string secret) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{tenant}:{callSid}:{expires}")));
}
