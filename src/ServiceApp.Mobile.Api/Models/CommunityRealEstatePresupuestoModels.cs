namespace RoyalApps.Areas.API.Models;

public class RegisterReport
{
    public Guid? SubjectId { get; set; }
    public string Subject { get; set; }
    public string Title { get; set; }
    public string Description { get; set; }
    public Guid? ApartmentId { get; set; }
}

public class AddAdvanceRequest
{
    public decimal Amount { get; set; }
    public string Description { get; set; }
    public Guid? CommunityId { get; set; }
}

public class RealEstateRequest
{
    public Guid? RealEstateId { get; set; }
    public Guid? ApartmentId { get; set; }
}

public class PresupuestoCreatePaymentIntentRequest
{
    public string Plan { get; set; }
    public string Tier { get; set; }
    public int? DocumentCount { get; set; }
    public string CountryCode { get; set; }
    public string Country { get; set; }
    public string CompanyEmail { get; set; }
    public string ClientEmail { get; set; }
    public string DocumentNumber { get; set; }
    public string DocNumber { get; set; }
    public string Trade { get; set; }
    // Price is calculated by the API from the selected plan and country.
    // Amount/Currency are response fields only, never trusted request inputs.
}

public class PresupuestoConfirmPaymentRequest
{
    public string PaymentIntentId { get; set; }
    public string Plan { get; set; }
    public int? DocumentCount { get; set; }
    public string Country { get; set; }
    public string CompanyEmail { get; set; }
    public string ClientEmail { get; set; }
    public string DocumentNumber { get; set; }
}
