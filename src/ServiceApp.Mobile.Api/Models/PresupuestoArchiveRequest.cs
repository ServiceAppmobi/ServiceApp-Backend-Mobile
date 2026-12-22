namespace RoyalApps.Areas.API.Models;

/// <summary>Fields used to generate and archive the complete Presupuesto, Garantía and Manual PDF bundle.
/// The document owner is always resolved from the authenticated CRM identity, never from this DTO.</summary>
public sealed class PresupuestoArchiveRequestDto
{
    public string PaymentIntentId { get; set; } = "";
    public string DocumentNumber { get; set; } = "";
    public string CustomerName { get; set; } = "";
    public string CustomerEmail { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string Address { get; set; } = "";
    public string ProviderName { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public DateTime? DocumentDate { get; set; }
    public string Date { get; set; } = "";

    public string Country { get; set; } = "";
    public string CountryCode { get; set; } = "";
    public string CountryLaw { get; set; } = "";
    public string CountryDescription { get; set; } = "";
    public string TaxId { get; set; } = "";
    public string ProviderPhone { get; set; } = "";
    public string ProviderEmail { get; set; } = "";
    public string InstallationDate { get; set; } = "";
    public string PaymentMethod { get; set; } = "";
    public string PackageName { get; set; } = "inicio";
    public decimal Labor { get; set; }
    public decimal Materials { get; set; }
    public decimal Discount { get; set; }
    public List<PresupuestoArchiveLineItemDto> Services { get; set; } = [];
}

public sealed class PresupuestoArchiveLineItemDto
{
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
}
