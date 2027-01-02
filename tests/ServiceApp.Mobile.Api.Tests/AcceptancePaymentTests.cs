using RoyalApps.Repositories;
using Stripe;

namespace ServiceApp.Mobile.Api.Tests;

public class AcceptancePaymentTests
{
    [Theory]
    [InlineData("succeeded", 500, 500, "eur", true)]
    [InlineData("processing", 500, 500, "eur", false)]
    [InlineData("requires_capture", 500, 0, "eur", false)]
    [InlineData("succeeded", 500, 499, "eur", false)]
    [InlineData("succeeded", 499, 499, "eur", false)]
    [InlineData("succeeded", 500, 500, "usd", false)]
    public void CapturedAmountMustMatch(string status, long amount, long received, string currency, bool expected)
    {
        Assert.Equal(expected, AcceptancePayments.Captured(new PaymentIntent { Status = status, Amount = amount, AmountReceived = received, Currency = currency }, 500, "eur"));
    }

    [Fact]
    public void PaymentCannotBeReusedAcrossOrdersOrProviders()
    {
        var provider = Guid.NewGuid(); var order = Guid.NewGuid();
        var intent = new PaymentIntent { CustomerId = "cus_test", Metadata = new() { ["purpose"] = "service_request_acceptance", ["provider_id"] = provider.ToString("D"), ["order_id"] = order.ToString("D") } };
        Assert.True(AcceptancePayments.Matches(intent, "cus_test", provider, order));
        Assert.False(AcceptancePayments.Matches(intent, "cus_other", provider, order));
        Assert.False(AcceptancePayments.Matches(intent, "cus_test", Guid.NewGuid(), order));
        Assert.False(AcceptancePayments.Matches(intent, "cus_test", provider, Guid.NewGuid()));
        intent.Metadata["purpose"] = "service_promotion";
        Assert.False(AcceptancePayments.Matches(intent, "cus_test", provider, order));
    }
}
