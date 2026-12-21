namespace RoyalApps.Areas.API.Models;

/// <summary>Fields used to generate and archive a quote PDF. Owner is never accepted from the client.</summary>
public sealed class PresupuestoArchiveRequestDto
{
    public string PaymentIntentId { get; set; }
    public string DocumentNumber { get; set; }
    public string CustomerName { get; set; }
    public string CustomerEmail { get; set; }
    public string ServiceName { get; set; }
    public string Address { get; set; }
    public string ProviderName { get; set; }
    public string Description { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; }
    public DateTime? DocumentDate { get; set; }
}
