using Newtonsoft.Json;

namespace RoyalApps.Areas.api.Models.AccountModel;

public class ServiceAreaUpdateRequest
{
    public long? companyBusinessAreaId { get; set; }
    public double? distance { get; set; }
    public double? radiusKm { get; set; }
}

public class ServiceAreaResponse
{
    public int? companyBusinessAreaId { get; set; }
    public double? distance { get; set; }
    public double? radiusKm { get; set; }
    public string label { get; set; }
}

public class UserProfileExtend
{
    public string UserId { get; set; }
    public Guid? Id { get; set; }
    public string Login { get; set; }
    // Legacy Android registration contract: phone activation returns the profile with a bearer token.
    public string AccessToken { get; set; }
    public string UserName { get; set; }
    public string Name { get; set; }
    public string FirstName { get; set; }
    public string LastName { get; set; }
    public string Email { get; set; }
    public string Phone { get; set; }
    public string CountryId { get; set; }
    public string Street { get; set; }
    public string Number { get; set; }
    public string Address { get; set; }
    public string City { get; set; }
    public string PostalCode { get; set; }
    public int AccountType { get; set; }
    public int? AccountTypeId { get; set; }
    public string AccountName { get; set; }
    public string CompanyName { get; set; }
    public string Nip { get; set; }
    public string CompanyDescription { get; set; }
    public int CompanyBusinessAreaId { get; set; }
    public string CompanyBusinessArea { get; set; }
    public List<ProvidedServiceModel> ProvidedServices { get; set; } = new();
    public string Country { get; set; }
    public string PriceList { get; set; }
    public bool OrderAcceptingFee { get; set; }
    public bool ConvertBalance { get; set; }
    public string Image { get; set; }
    public double? Lat { get; set; }
    public double? Lng { get; set; }
    public string StripeCustomerId { get; set; }
    public string PhotoBase64 { get; set; }
    public bool AiReceptionist { get; set; }
    public List<object> Apartments { get; set; } = new();
}

public class ChangePasswordRequest
{
    public string OldPassword { get; set; }
    public string NewPassword { get; set; }
    public string ConfirmPassword { get; set; }
}

public class PasswordResetRequest
{
    public string Login { get; set; }
    public string Email { get; set; }
    public string Phone { get; set; }
}

public class TokenRequest
{
    public string UserName { get; set; }
    public string Password { get; set; }
}

public class UploadUserPhoto
{
    public string ImageBase64 { get; set; }
}

public class ServiceEnabledResponse
{
    // Android and iOS legacy clients deserialize this field as "value".
    [JsonProperty("value")]
    public bool Value { get; set; }
    public string Price { get; set; }
    public string Currency { get; set; }
}

public class CreditCard
{
    public string Number { get; set; }
    public string CardHolderName { get; set; }
    public int ExpirationMonth { get; set; }
    public int ExpirationYear { get; set; }
    public string Cvv { get; set; }
    public int? CardTypeId { get; set; }
}


public class EmailMessageModel
{
    public DateTime? createAt { get; set; }
    public string emailFrom { get; set; }
    public string emailTo { get; set; }
    public string topic { get; set; }
    public string messageBody { get; set; }
}


public class ProvidedServiceModel
{
    public string serviceId { get; set; }
    public string name { get; set; }
}

public class ApartmentInfo
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Role { get; set; }
}
public class ApartmentPayment
{
    public string Date { get; set; }
    public string Amount { get; set; }
}
public class HomeScreenModel
{
    public string PropertyBalance { get; set; }
    public string MonthlyRent { get; set; }
    public string ApartmentName { get; set; }
    public string ApartmentAddress { get; set; }
    public string PaymentDueDate { get; set; }
    public string MeetingDate { get; set; }
    public List<ApartmentPayment> Payments { get; set; } = new();
}
