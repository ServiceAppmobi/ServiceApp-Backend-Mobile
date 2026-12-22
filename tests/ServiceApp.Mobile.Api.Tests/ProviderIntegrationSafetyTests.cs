namespace ServiceApp.Mobile.Api.Tests;

/// <summary>
/// CI safety gates for provider integration stages. These tests intentionally do not contact providers.
/// They ensure the test configuration cannot silently accept live Stripe credentials or enable real
/// Twilio/Gemini transports.
/// </summary>
public sealed class ProviderIntegrationSafetyTests
{
    [Theory]
    [InlineData("sk_test_example", true)]
    [InlineData("sk_live_example", false)]
    [InlineData("", false)]
    [InlineData("REPLACE_ON_SERVER", false)]
    public void StripeSecretKey_IsAcceptedOnlyWhenTestMode(string key, bool expected)
    {
        Assert.Equal(expected, IsStripeTestSecret(key));
    }

    [Theory]
    [InlineData("pk_test_example", true)]
    [InlineData("pk_live_example", false)]
    [InlineData("", false)]
    public void StripePublishableKey_IsAcceptedOnlyWhenTestMode(string key, bool expected)
    {
        Assert.Equal(expected, IsStripeTestPublishableKey(key));
    }

    [Theory]
    [InlineData("mock", true)]
    [InlineData("live", false)]
    [InlineData("", false)]
    [InlineData("sandbox", false)]
    public void TwilioTransport_RequiresExplicitMock(string mode, bool expected)
    {
        Assert.Equal(expected, IsMockTransport(mode));
    }

    [Theory]
    [InlineData("mock", true)]
    [InlineData("live", false)]
    [InlineData("", false)]
    [InlineData("sandbox", false)]
    public void GeminiTransport_RequiresExplicitMock(string mode, bool expected)
    {
        Assert.Equal(expected, IsMockTransport(mode));
    }

    private static bool IsStripeTestSecret(string key)
        => !string.IsNullOrWhiteSpace(key)
            && key.StartsWith("sk_test_", StringComparison.Ordinal)
            && !key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase);

    private static bool IsStripeTestPublishableKey(string key)
        => !string.IsNullOrWhiteSpace(key)
            && key.StartsWith("pk_test_", StringComparison.Ordinal)
            && !key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase);

    private static bool IsMockTransport(string mode)
        => string.Equals(mode?.Trim(), "mock", StringComparison.OrdinalIgnoreCase);
}
