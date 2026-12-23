namespace RoyalApps.Areas.API.Models;

public class OpenRequestMapPin
{
    public Guid id { get; set; }
    public string serviceType { get; set; }
    public string city { get; set; }
    public double lat { get; set; }
    public double lng { get; set; }
    public double distanceKm { get; set; }
}

public class PromotionRecipientModel
{
    public Guid id { get; set; }
    public string displayName { get; set; }
    public string city { get; set; }
    public double distanceKilometers { get; set; }
}

public class OrderAcceptCost
{
    public decimal Price { get; set; }
    public string Currency { get; set; }
}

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
    public string issueDescription { get; set; }
    public string Address { get; set; }
    public double? lat { get; set; }
    public double? lng { get; set; }
    public string distanceToCustomer { get; set; }
    public string phone { get; set; }
    public string name { get; set; }
    public string lastname { get; set; }
    public List<string> photos { get; set; } = new();
    public bool? paymentStarted { get; set; }
    public bool? isPaymentRequired { get; set; }
    public Guid? customerId { get; set; }
    public DateTime? CreatedOn { get; set; }
    public DateTime? RealizationDate { get; set; }
    public int? StatusCode { get; set; }
    public int rating { get; set; } = -1;
    public string opinion { get; set; }
    public bool IsPaid { get; set; }
}

public class OrderRequestBase
{
    [Newtonsoft.Json.JsonProperty("id")]
    public string id { get; set; }
    public Guid OrderId { get; set; }
    public string PromoCode { get; set; }
}

public class OrderRealizationDateRequest
{
    [Newtonsoft.Json.JsonProperty("id")]
    public string id { get; set; }
    public Guid OrderId { get; set; }
    public DateTime? RealizationDate { get; set; }
    public string Description { get; set; }
    public DateTime? StartDateTime { get; set; }
    public DateTime? EndDateTime { get; set; }
    public string IssueDescription { get; set; }
}

public class OrderOpinionRequest
{
    [Newtonsoft.Json.JsonProperty("id")]
    public string id { get; set; }
    public Guid OrderId { get; set; }
    public int Rating { get; set; }
    public string Opinion { get; set; }
}

public class CloseOrderRequest
{
    [Newtonsoft.Json.JsonProperty("id")]
    public string id { get; set; }
    public Guid OrderId { get; set; }
}

public class DeleteOrderRequest
{
    [Newtonsoft.Json.JsonProperty("id")]
    public string id { get; set; }
    public Guid OrderId { get; set; }
}

public class RegisterServiceModel
{
    public Guid ServiceTypeId { get; set; }
    public string serviceId { get; set; }
    public string Description { get; set; }
    public string issueDescription { get; set; }
    public string Address { get; set; }
    public string PlaceType { get; set; }
    public string countryId { get; set; }
    public string city { get; set; }
    public string postalCode { get; set; }
    public string street { get; set; }
    public string number { get; set; }
    public string lat { get; set; }
    public string lng { get; set; }
    public List<string> serviceProviders { get; set; } = new();
    public List<string> photos { get; set; } = new();
    public DateTime? EndDateTime { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public DateTime? RealizationDate { get; set; }
    public DateTime? StartDateTime { get; set; }
    public List<Guid> ProviderIds { get; set; } = new();
}

public class GetServiceModel
{
    [Newtonsoft.Json.JsonProperty("id")]
    public string id { get; set; }
    public Guid OrderId { get; set; }
}

public class ServiceProviderInputModel
{
    [Newtonsoft.Json.JsonProperty("id")]
    public string id { get; set; }
    public Guid ProviderId { get; set; }
}

public class UserModel
{
    public Guid UserId { get; set; }
}

public class GetCompaniesModel
{
    public Guid? ServiceTypeId { get; set; }
    public string serviceId { get; set; }
    public string placeType { get; set; }
    public string lat { get; set; }
    public string lng { get; set; }
    public string countryId { get; set; }
    public string city { get; set; }
    public string postalCode { get; set; }
    public string street { get; set; }
    public string number { get; set; }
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
    public string Street { get; set; }
    public string StreetNumber { get; set; }
    public string streetNr { get; set; }
    public string PostalCode { get; set; }
    public string City { get; set; }
    public string Country { get; set; }
    public string Photo { get; set; }
    public int? DistanceArea { get; set; }
    public int businessArea { get; set; }
    public string businessAreaValue { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double lat { get; set; }
    public double lng { get; set; }
    public double AverageRating { get; set; }
    public int rating { get; set; }
    public int RatingsNumber { get; set; }
    public int Distance { get; set; }
}

public class ProviderOpinionModel
{
    public string name { get; set; }
    public int rating { get; set; }
    public string opinion { get; set; }
}

public class ServiceGroupModel
{
    public Guid serviceGroupId { get; set; }
    public Guid Id => serviceGroupId;
    public string name { get; set; }
}

public class AcceptanceVerifyRequest
{
    // iOS sends { id, acceptanceId }; older clients may send { orderId, sessionId }.
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public string AcceptanceId { get; set; }
    public string SessionId { get; set; }
}

public class AcceptancePixRequest
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public string AcceptanceId { get; set; }
    public string PayerName { get; set; }
    public string PayerEmail { get; set; }
    public string TaxId { get; set; }
}

public sealed class ArrivalLocationRequest
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public double Accuracy { get; set; }
    public DateTimeOffset? CapturedUtc { get; set; }
    public bool Mock { get; set; }
}

public sealed class NearbyPartnerMapPin
{
    public Guid id { get; set; }
    public string name { get; set; }
    public double lat { get; set; }
    public double lng { get; set; }
    public int openFrom { get; set; } = 0;
    public int openTo { get; set; } = 24;
}
