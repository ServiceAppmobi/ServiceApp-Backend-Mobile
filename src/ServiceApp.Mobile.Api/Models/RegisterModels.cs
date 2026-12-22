namespace RoyalApps.Areas.API.Models;

public class RegisterModel
{
    public string login { get; set; }
    public string password { get; set; }
    public string code { get; set; }
    public string name { get; set; }
    public string surname { get; set; }
    public string street { get; set; }
    public string number { get; set; }
    public string countryCode { get; set; }
    public string accountType { get; set; }
    public double? lat { get; set; }
    public double? lng { get; set; }
    public double? latitude { get; set; }
    public double? longitude { get; set; }
    public string confirmPassword { get; set; }
    public string firstName { get; set; }
    public string lastName { get; set; }
    public string email { get; set; }
    public string phone { get; set; }
    public string countryId { get; set; }
    public string prefix { get; set; }
    public string address { get; set; }
    public string city { get; set; }
    public string postalCode { get; set; }
    public string culture { get; set; }
    public string socialId { get; set; }
    public string socialProvider { get; set; }
}

public class RegisterServiceProviderModel : RegisterModel
{
    public string companyName { get; set; }
    public string companyNIP { get; set; }
    public string nip { get; set; }
    public string companyDesc { get; set; }
    public string description { get; set; }
    public string companyBusinessArea { get; set; }
    public int? distanceArea { get; set; }
    public List<RegisterServiceTypeModel> ProvidedServices { get; set; } = new();
    public List<Guid> serviceTypes { get; set; } = new();
}

public class RegisterServiceTypeModel
{
    public string serviceId { get; set; }
}

public class SMSVerification
{
    public string phone { get; set; }
    public string prefix { get; set; }
    public string countryId { get; set; }
    public string login { get; set; }
}

public class SmsCodeVerification
{
    public string phone { get; set; }
    public string code { get; set; }
    public string login { get; set; }
}

public class RequestContactModel
{
    public List<string> phoneNumbers { get; set; } = new();
}

public class CultureModel
{
    public string Culture { get; set; }
}
