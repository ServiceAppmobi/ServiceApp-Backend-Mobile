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

public class BraintreePaymentRequest
{
    public string Nonce { get; set; }
    public decimal Amount { get; set; }
    public string CustomerId { get; set; }
    public Guid? OrderId { get; set; }
    public string Description { get; set; }
}
