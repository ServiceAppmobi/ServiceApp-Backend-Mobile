namespace RoyalApps.Areas.API.Models;

public class CountryModel
{
    public Guid id { get; set; }
    public string name { get; set; }
    public string areaCode { get; set; }
    public string countryCode { get; set; }
    public bool aiReceptionist { get; set; }
}

public class ServiceIdModel
{
    public Guid id { get; set; }
    public Guid serviceId { get; set; }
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
