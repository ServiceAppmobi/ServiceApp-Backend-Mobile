using Microsoft.Extensions.Configuration;
using Stripe;

namespace RoyalApps.Repositories;

// Pin all mobile payment flows to the verified ServiceApp S.L. account ID.
// A key from another legal entity must fail closed even if it is valid Stripe.
public static class StripeAccountGuard
{
    public static async Task ValidateAsync(IConfiguration config, CancellationToken ct)
    {
        var expected = config["Stripe:ExpectedAccountId"] ?? config["AppSettings:StripeExpectedAccountId"];
        var secret = config["AppSettings:StripeSecretKey"] ?? config["Stripe:SecretKey"];
        var publishable = config["AppSettings:Stripe_Publishable_Key"] ?? config["AppSettings:StripePublishableKey"]
            ?? config["Stripe:PublishableKey"] ?? config["Stripe_Publishable_Key"] ?? config["StripePublishableKey"]
            ?? Environment.GetEnvironmentVariable("STRIPE_PUBLISHABLE_KEY");
        if (string.IsNullOrWhiteSpace(expected) || !expected.StartsWith("acct_", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(publishable))
            throw new InvalidOperationException("ServiceApp Stripe account or keys are not configured.");
        var live = secret.StartsWith("sk_live_", StringComparison.Ordinal) || secret.StartsWith("rk_live_", StringComparison.Ordinal);
        if (!live || !publishable.StartsWith("pk_live_", StringComparison.Ordinal))
            throw new InvalidOperationException("ServiceApp mobile payments require matching live Stripe keys.");
        var account = await new AccountService(new StripeClient(secret)).GetSelfAsync(cancellationToken: ct);
        if (!string.Equals(account.Id, expected.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("Configured Stripe key does not belong to the verified ServiceApp account.");
    }
}
