using System.Text.Json.Serialization;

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
}

public class OrderRequestBase
{
    public Guid OrderId { get; set; }
    public Guid Id { get; set; }
    public string PromoCode { get; set; }

    public Guid GetEffectiveOrderId() => OrderId != Guid.Empty ? OrderId : Id;
}

public class OrderRealizationDateRequest
{
    public Guid OrderId { get; set; }
    public DateTime? RealizationDate { get; set; }
    public string Description { get; set; }
}

public class OrderOpinionRequest
{
    public Guid OrderId { get; set; }
    public int Rating { get; set; }
    public string Opinion { get; set; }
}

public class CloseOrderRequest
{
    public Guid OrderId { get; set; }
}

public class DeleteOrderRequest
{
    public Guid OrderId { get; set; }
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
    [JsonPropertyName("id")]
    public Guid Id { get; set; }
    [JsonIgnore]
    public Guid EffectiveOrderId => OrderId != Guid.Empty ? OrderId : Id;
    public string SessionId { get; set; }
    public string AcceptanceId { get; set; }
}

public class AcceptancePixRequest
{
    public Guid OrderId { get; set; }
    [JsonPropertyName("id")]
    public Guid Id { get; set; }
    [JsonIgnore]
    public Guid EffectiveOrderId => OrderId != Guid.Empty ? OrderId : Id;
    public string AcceptanceId { get; set; }
    public string PayerName { get; set; }
    public string PayerEmail { get; set; }
    public string TaxId { get; set; }
}

public class PromotionRecipientModel
{
    public Guid id { get; set; }
    public string displayName { get; set; }
    public string city { get; set; }
    public double distanceKilometers { get; set; }
}

public class PromotionPushPayload
{
    public Guid promotionId { get; set; }
    public Guid serviceId { get; set; }
    public string serviceName { get; set; }
    public Guid providerContactId { get; set; }
    public string providerName { get; set; }
    public string description { get; set; }
    public DateTime validUntil { get; set; }
}

public class ArrivalOrderModel
{
    public Guid id { get; set; }
    public double latitude { get; set; }
    public double longitude { get; set; }
    public bool active { get; set; }
    public DateTime? dayStartUtc { get; set; }
    public DateTime? dayEndUtc { get; set; }
    public DateTime? appointmentUtc { get; set; }
}

public class ArrivalLocationRequest
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public double Accuracy { get; set; }
    public DateTime? CapturedUtc { get; set; }
    public bool Mock { get; set; }
}
