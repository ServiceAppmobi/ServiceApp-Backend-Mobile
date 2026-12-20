namespace RoyalApps.Areas.API.Models;

public class RegisterReport
{
    public Guid? SubjectId { get; set; }
    public string Subject { get; set; }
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
    public string Trade { get; set; }
    public long? Amount { get; set; }
    public string Currency { get; set; }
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

public class ReceptionistProvisionRequest
{
    public string BusinessName { get; set; }
    public string OwnerPhone { get; set; }
    public string Country { get; set; }
    public string Language { get; set; }
}

public class ReceptionistConfigDto
{
    public string BusinessName { get; set; }
    public string Greeting { get; set; }
    public string VoiceId { get; set; }
    public string Language { get; set; }
    public bool Enabled { get; set; } = true;
}

public class ReceptionistPushTokenRequest
{
    public string Token { get; set; }
    public string Platform { get; set; }
}

public class ReceptionistUpdateCallStatusRequest
{
    public string Status { get; set; }
    public string Notes { get; set; }
}

public class ReceptionistCheckoutRequest
{
    public string PlanId { get; set; }
    public string Currency { get; set; }
}

public class ReceptionistPixRequest
{
    public string PlanId { get; set; }
    public string TaxId { get; set; }
}

public class ReceptionistVerifyPaymentRequest
{
    public string SessionId { get; set; }
    public string PaymentIntentId { get; set; }
}
