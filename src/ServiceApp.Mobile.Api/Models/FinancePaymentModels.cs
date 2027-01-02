namespace RoyalApps.Areas.API.Models;

public class FinanceItemModel
{
    public Guid Id { get; set; }
    public string Name { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; }
    public DateTime? DueDate { get; set; }
    public bool IsPaid { get; set; }
}

public class RentBalanceModel
{
    public decimal Balance { get; set; }
    public string Currency { get; set; }
}

public class BeginPaymentRequest
{
    public Guid? OrderId { get; set; }
    public long Amount { get; set; }
    public string Currency { get; set; } = "eur";
    public string PaymentMethodId { get; set; }
    public string Description { get; set; }
}

public class SendServicePromotionRequest
{
    public Guid? ServiceTypeId { get; set; }
    public Guid? IdempotencyKey { get; set; }
    public long? ExpectedTotalAmountMinor { get; set; }
    public string ExpectedCurrency { get; set; }
    public string ExpectedPriceId { get; set; }
    public double RadiusKm { get; set; } = 10;
    public int? MaxRecipients { get; set; }
    public string Message { get; set; }
    public long Amount { get; set; }
    public string Currency { get; set; } = "eur";
}

public class PromotionQuoteRequest
{
    public int? RecipientCount { get; set; }
    public double? RadiusKm { get; set; }
    public Guid? ServiceTypeId { get; set; }
}

public class PromotionPaymentVerifyRequest
{
    public string PromotionId { get; set; }
    public string PaymentIntentId { get; set; }
}

public class BraintreePaymentRequest
{
    public string Nonce { get; set; }
    public decimal Amount { get; set; }
    public string CustomerId { get; set; }
    public Guid? OrderId { get; set; }
    public string Description { get; set; }
}

