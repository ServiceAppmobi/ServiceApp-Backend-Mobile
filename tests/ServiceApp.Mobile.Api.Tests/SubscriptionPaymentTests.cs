using RoyalApps.Areas.API;
using Stripe;

namespace ServiceApp.Mobile.Api.Tests;

public class SubscriptionPaymentTests
{
    [Theory]
    [InlineData("active", "paid", 1000, "eur", "price_expected", true)]
    [InlineData("active", "open", 0, "eur", "price_expected", false)]
    [InlineData("trialing", "paid", 1000, "eur", "price_expected", false)]
    [InlineData("active", "paid", 0, "eur", "price_expected", false)]
    [InlineData("active", "paid", 1000, "usd", "price_expected", false)]
    [InlineData("active", "paid", 1000, "eur", "price_other", false)]
    public void PaidInvoiceAndExactPlanRequired(string status, string invoiceStatus, long paid, string currency, string priceId, bool expected)
    {
        var subscription = new Subscription
        {
            Status = status, CustomerId = "cus_test", CurrentPeriodEnd = DateTime.UtcNow.AddDays(10),
            LatestInvoice = new Invoice { Status = invoiceStatus, AmountPaid = paid, AmountDue = paid, Currency = currency,
                PaymentIntent = new PaymentIntent { CustomerId = "cus_test", Status = "succeeded", Amount = paid, AmountReceived = paid, Currency = currency } },
            Items = new StripeList<SubscriptionItem> { Data = new() { new SubscriptionItem { Price = new Price { Id = priceId } } } }
        };
        Assert.Equal(expected, ReceptionistController.PaidSubscription(subscription, "price_expected", "eur"));
    }
}
