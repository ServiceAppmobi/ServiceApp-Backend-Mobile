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

public class StripePriceInfo
{
    public string Currency { get; set; }
    public decimal? Amount { get; set; }
    public string ProductId { get; set; }
    public string PriceId { get; set; }
    public string Last4 { get; set; }
    public string Brand { get; set; }
    public string CurrencyCode { get; set; }
    public long AmountMinor { get; set; }
}

public class AcceptanceOrderState
{
    public bool Found { get; set; }
    public bool BelongsToProvider { get; set; }
    public bool AlreadyAccepted { get; set; }
    public bool IsUnavailable { get; set; }
    public bool IsInactive { get; set; }
    public bool PaymentRequired { get; set; }
    public string CountryName { get; set; }
    public Guid AccountId { get; set; }
}

public class AcceptancePriceInfo
{
    public long AmountMinor { get; set; }
    public string Currency { get; set; }
    public string ProductId { get; set; }
    public string PriceId { get; set; }
    public string CountryName { get; set; }
}

public class AcceptancePixData
{
    public Stripe.PaymentIntent PaymentIntent { get; set; }
    public string PixCode { get; set; }
    public string QrImageUrl { get; set; }
    public long? ExpiresAt { get; set; }
    public long AmountMinor { get; set; }
    public string Currency { get; set; }
}

public class AcceptanceVerifyResult
{
    public string Outcome { get; set; }
    public string Message { get; set; }
    public string PaymentIntentId { get; set; }
    public string PaymentIntentStatus { get; set; }
}

public class AcceptanceCancelResult
{
    public bool Success { get; set; }
    public string Status { get; set; }
    public string Message { get; set; }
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
    public double RadiusKm { get; set; } = 10;
    public int? MaxRecipients { get; set; }
    public string Message { get; set; }
    public long Amount { get; set; }
    public string Currency { get; set; } = "eur";
}

public class PromotionQuoteRequest
{
    public int RecipientCount { get; set; }
}

public class PromotionCheckoutRequest
{
    public Guid ServiceId { get; set; }
    public int RecipientCount { get; set; }
    public long ExpectedTotalAmountMinor { get; set; }
    public string ExpectedCurrency { get; set; }
    public string ExpectedPriceId { get; set; }
    public bool ExpectedPaymentRequired { get; set; }
    public string IdempotencyKey { get; set; }
}

public class PromotionPixRequest
{
    public string CampaignId { get; set; }
    public string PayerName { get; set; }
    public string PayerEmail { get; set; }
    public string TaxId { get; set; }
}

public class BraintreePaymentRequest
{
    public string Nonce { get; set; }
    public decimal Amount { get; set; }
    public string CustomerId { get; set; }
    public Guid? OrderId { get; set; }
    public string Description { get; set; }
}
