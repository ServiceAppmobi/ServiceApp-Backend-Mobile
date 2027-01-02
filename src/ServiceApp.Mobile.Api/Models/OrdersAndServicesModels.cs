using System.Globalization;
using Newtonsoft.Json;

namespace RoyalApps.Areas.API.Models;

public class OrderSummaryModel
{
    public Guid id { get; set; }
    public Guid OrderId => id;
    public string serviceId { get; set; }
    public string serviceName { get; set; }
    public string serviceProvider { get; set; }
    public string startDateTime { get; set; }
    public string endDateTime { get; set; }
    public string closedDateTime { get; set; }
    public string street { get; set; }
    public string number { get; set; }
    public string postalCode { get; set; }
    public string city { get; set; }
    public string country { get; set; }
    public string countryId { get; set; }
    public string Subject { get; set; }
    public string Description { get; set; }
    public string Address { get; set; }
    public DateTime? CreatedOn { get; set; }
    public DateTime? RealizationDate { get; set; }
    public int? StatusCode { get; set; }
    public int rating { get; set; } = -1;
    public string opinion { get; set; }
    public bool IsPaid { get; set; }
    public string issueDescription { get; set; }
    public string name { get; set; }
    public string lastname { get; set; }
    public string phone { get; set; }
    public double? lat { get; set; }
    public double? lng { get; set; }
    public bool paymentStarted { get; set; }
    public bool isPaymentRequired { get; set; }
    public string distanceToCustomer { get; set; }
}

public class OrderRequestBase
{
    public Guid OrderId { get; set; }
    public string PromoCode { get; set; }
}

public class OrderRealizationDateRequest
{
    public Guid OrderId { get; set; }
    public DateTime? RealizationDate { get; set; }
    public DateTime? EndDateTime { get; set; }
    public string Description { get; set; }

    // Existing mobile releases send id/startDateTime/issueDescription.
    [JsonProperty("id")]
    public Guid LegacyId { set { if (OrderId == Guid.Empty) OrderId = value; } }

    [JsonProperty("startDateTime")]
    public DateTime? LegacyStartDateTime { set { if (!RealizationDate.HasValue) RealizationDate = value; } }

    [JsonProperty("issueDescription")]
    public string IssueDescription
    {
        set { if (!string.IsNullOrWhiteSpace(value)) Description = value; }
    }
}

public class OrderOpinionRequest
{
    public Guid OrderId { get; set; }
    [JsonProperty("id")]
    public Guid LegacyId { set { if (OrderId == Guid.Empty) OrderId = value; } }
    public int Rating { get; set; }
    public string Opinion { get; set; }
}

public class CloseOrderRequest
{
    public Guid OrderId { get; set; }
    [JsonProperty("id")]
    public Guid LegacyId { set { if (OrderId == Guid.Empty) OrderId = value; } }
}

public class DeleteOrderRequest
{
    public Guid OrderId { get; set; }
    [JsonProperty("id")]
    public Guid LegacyId { set { if (OrderId == Guid.Empty) OrderId = value; } }
}

public class RegisterServiceModel
{
    public Guid ServiceTypeId { get; set; }
    public string Description { get; set; }
    public string Address { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public DateTime? RealizationDate { get; set; }
    public List<Guid> ProviderIds { get; set; } = new();

    // Full compatibility with the legacy Android/iOS RegisterServiceModel.
    public string CountryId { get; set; }
    public string City { get; set; }
    public string Street { get; set; }
    public string PostalCode { get; set; }
    public string Number { get; set; }
    public string PlaceType { get; set; }
    public string StartDateTime { get; set; }
    public string EndDateTime { get; set; }
    public List<string> Photos { get; set; } = new();
    public string PromotionValidUntil { get; set; }

    [JsonProperty("serviceId")]
    public string LegacyServiceId
    {
        set { if (Guid.TryParse(value, out var id)) ServiceTypeId = id; }
    }

    [JsonProperty("issueDescription")]
    public string LegacyIssueDescription
    {
        set { if (!string.IsNullOrWhiteSpace(value)) Description = value; }
    }

    [JsonProperty("lat")]
    public string LegacyLatitude
    {
        set { if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) Latitude = parsed; }
    }

    [JsonProperty("lng")]
    public string LegacyLongitude
    {
        set { if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) Longitude = parsed; }
    }

    [JsonProperty("serviceProviders")]
    public List<string> LegacyServiceProviders
    {
        set
        {
            if (value == null) return;
            foreach (var item in value)
                if (Guid.TryParse(item, out var id) && !ProviderIds.Contains(id))
                    ProviderIds.Add(id);
        }
    }
}

public class GetServiceModel
{
    public Guid OrderId { get; set; }
}

public class ServiceProviderInputModel
{
    public Guid ProviderId { get; set; }
}

public class UserModel
{
    public Guid UserId { get; set; }
}

public class GetCompaniesModel
{
    public Guid? ServiceTypeId { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? RadiusKm { get; set; }

    // Compatibility with the established Android/iOS request DTO
    // (serviceId, lat, lng, placeType and address fields).
    public string PlaceType { get; set; }
    public string City { get; set; }
    public string Street { get; set; }
    public string PostalCode { get; set; }
    public string Number { get; set; }
    public string CountryId { get; set; }

    [JsonProperty("serviceId")]
    public string LegacyServiceId
    {
        set { if (Guid.TryParse(value, out var id)) ServiceTypeId = id; }
    }

    [JsonProperty("lat")]
    public string LegacyLatitude
    {
        set { if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var valueParsed)) Latitude = valueParsed; }
    }

    [JsonProperty("lng")]
    public string LegacyLongitude
    {
        set { if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var valueParsed)) Longitude = valueParsed; }
    }
}

public class TypeServiceModel
{
    public string ServiceGroupId { get; set; }
    public string Distance { get; set; }
}

public class ServiceProviderSummaryModel
{
    public Guid Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    public string Phone { get; set; }
    public string Email { get; set; }
    public string Address { get; set; }
    public string City { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double AverageRating { get; set; }

    // Compatibility fields consumed by the existing Android and iOS provider cards.
    public string Street { get; set; }
    public string StreetNr { get; set; }
    public string PostalCode { get; set; }
    public string Country { get; set; }
    public int BusinessArea { get; set; }
    public string BusinessAreaValue { get; set; }
    public int RatingsNumber { get; set; }
    public int Rating { get; set; }
    public double Lat { get; set; }
    public double Lng { get; set; }
    public int Distance { get; set; }
}

public class ServiceGroupModel
{
    public Guid serviceGroupId { get; set; }
    public Guid Id => serviceGroupId;
    public string name { get; set; }
}

public class AcceptanceVerifyRequest
{
    public Guid OrderId { get; set; }
    public string SessionId { get; set; }
}

public class AcceptancePixRequest
{
    public Guid OrderId { get; set; }
    public string TaxId { get; set; }
}


public class OrderAcceptCostModel
{
    public bool Value { get; set; }
    public string Price { get; set; }
    public string Currency { get; set; }
}
