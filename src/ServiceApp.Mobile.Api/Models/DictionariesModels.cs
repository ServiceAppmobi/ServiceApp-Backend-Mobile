namespace RoyalApps.Areas.API.Models;

public class CountryModel
{
    public Guid id { get; set; }
    public string name { get; set; }
    public string prefix { get; set; }
    public string countryCode { get; set; }
}

public class ServiceIdModel
{
    public Guid id { get; set; }
    public string name { get; set; }
}

public class FailureSubject
{
    public Guid Id { get; set; }
    public string Name { get; set; }
}

public class DistanceAreaModel
{
    public int? id { get; set; }
    public string value { get; set; }
}

public class CreditCardType
{
    public int Id { get; set; }
    public string Name { get; set; }
}
