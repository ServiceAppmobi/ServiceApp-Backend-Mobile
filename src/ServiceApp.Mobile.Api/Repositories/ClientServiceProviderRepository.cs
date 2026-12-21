using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Infrastructure.Notifications;
using RoyalApps.Infrastructure.Localization;
using Newtonsoft.Json;

namespace RoyalApps.Repositories;

public interface IClientOrderRepository
{
    List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode);
    BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request);
    BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request);
    BaseOperationResult CloseOrder(Guid contactId, Guid orderId);
    BaseOperationResult DeletePendingOrder(Guid contactId, Guid orderId);
    Guid? GetOrderProviderContactId(Guid orderId);
}

public interface IServiceRepository
{
    Guid RegisterServiceRequest(Guid contactId, RegisterServiceModel request);
    OrderSummaryModel GetServiceRequest(Guid orderId);
    ServiceProviderSummaryModel GetServiceProvider(Guid providerId);
    List<OrderSummaryModel> GetServiceProviderOpinions(Guid providerId);
    List<ServiceProviderSummaryModel> GetServiceProviders(GetCompaniesModel request);
    List<ServiceGroupModel> GetServicesGroups(CultureInfo culture);
    List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture);
    List<PromotionRecipientModel> GetPromotionRecipients(Guid providerId, double radiusKilometers, int? maxRecipients = null);
    List<object> GetNearbyProviderMapPins(double latitude, double longitude, int radiusMeters);
    Task SendServicePromotionNotificationsAsync(IDictionary<string, string> metadata, CultureInfo culture, CancellationToken cancellationToken = default);
}

public interface IProviderOrderRepository
{
    List<OrderSummaryModel> GetProviderOrders(Guid contactId, int infoStatusCode);
    List<OrderSummaryModel> GetPendingOrders(Guid contactId);
    List<OrderSummaryModel> GetAcceptedOrders(Guid contactId);
    OrderSummaryModel GetAcceptedOrderDetails(Guid contactId, Guid orderId);
    OrderSummaryModel GetPendingOrderDetails(Guid contactId, Guid orderId);
    BaseOperationResult AcceptOrder(Guid contactId, Guid orderId);
    BaseOperationResult RejectOrder(Guid contactId, Guid orderId);
    BaseOperationResult MarkOrderAsPaid(Guid contactId, Guid orderId);
    Guid? GetOrderClientContactId(Guid orderId);
    List<ArrivalOrderModel> GetArrivalOrders(Guid contactId);
    bool IsActiveAcceptedOrder(Guid contactId, Guid orderId);
    OrderAcceptCostModel GetOrderAcceptCost(Guid contactId);
    AcceptanceOrderStateModel GetAcceptanceState(Guid contactId, Guid orderId);
}

public class ClientOrderRepository : IClientOrderRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public ClientOrderRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_uslugazleconaprzez", ConditionOperator.Equal, contactId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, statusCode)
                }
            },
            TopCount = 50
        };
        query.AddOrder("createdon", OrderType.Descending);

        return service.RetrieveMultiple(query).Entities.Select(MapOrder).ToList();
    }

    public BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", request.OrderId);
        if (request.RealizationDate.HasValue) entity["new_datarozpoczeciazlecenia"] = request.RealizationDate.Value;
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", request.OrderId);
        var crmRating = ToCrmRating(request.Rating);
        if (crmRating != null) entity["new_zadowoleniezuslugi"] = crmRating;
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult CloseOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["statuscode"] = new OptionSetValue(100000000) // Closed
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult DeletePendingOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["statuscode"] = new OptionSetValue(100000001) // Deleted
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }


    public Guid? GetOrderProviderContactId(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var order = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet("new_firmaprzyjmujacazlecenie"));
        var accountId = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie")?.Id;
        if (!accountId.HasValue) return null;
        var account = service.Retrieve("account", accountId.Value, new ColumnSet("primarycontactid"));
        return account.GetAttributeValue<EntityReference>("primarycontactid")?.Id;
    }

    internal static OrderSummaryModel MapOrder(Entity e)
    {
        var serviceRef = e.GetAttributeValue<EntityReference>("new_rodzajuslugi");
        var providerRef = e.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        var countryRef = e.GetAttributeValue<EntityReference>("new_panstwo");
        var startDt = e.GetAttributeValue<DateTime?>("new_datarozpoczeciazlecenia");
        var endDt = e.GetAttributeValue<DateTime?>("new_datazakonczeniazlecenia");
        var closedDt = e.GetAttributeValue<DateTime?>("new_datazamknieciazlecenia");
        var street = e.GetAttributeValue<string>("new_ulica");
        var number = e.GetAttributeValue<string>("new_numer");
        var city = e.GetAttributeValue<string>("new_miejscowosc");
        var postal = e.GetAttributeValue<string>("new_kodpocztowy");

        return new OrderSummaryModel
        {
            id = e.Id,
            serviceId = serviceRef?.Id.ToString(),
            serviceName = serviceRef?.Name ?? e.GetAttributeValue<string>("new_name"),
            serviceProvider = providerRef?.Name,
            startDateTime = startDt?.ToString("yyyy-MM-dd HH:mm"),
            endDateTime = endDt?.ToString("yyyy-MM-dd HH:mm"),
            closedDateTime = closedDt?.ToString("yyyy-MM-dd HH:mm"),
            street = street,
            number = number,
            postalCode = postal,
            city = city,
            country = countryRef?.Name,
            countryId = countryRef?.Id.ToString(),
            Subject = e.GetAttributeValue<string>("new_name"),
            Address = $"{street} {number}, {city}".Trim(' ', ','),
            CreatedOn = e.GetAttributeValue<DateTime?>("createdon"),
            RealizationDate = startDt,
            StatusCode = e.GetAttributeValue<OptionSetValue>("statuscode")?.Value,
            rating = FromCrmRating(e.GetAttributeValue<OptionSetValue>("new_zadowoleniezuslugi"))
        };
    }

    private static int FromCrmRating(OptionSetValue val) => val?.Value switch
    {
        100000005 => 0,
        100000000 => 1,
        100000001 => 2,
        100000002 => 3,
        100000003 => 4,
        100000004 => 5,
        _ => -1
    };

    private static OptionSetValue ToCrmRating(int rating) => rating switch
    {
        0 => new OptionSetValue(100000005),
        1 => new OptionSetValue(100000000),
        2 => new OptionSetValue(100000001),
        3 => new OptionSetValue(100000002),
        4 => new OptionSetValue(100000003),
        5 => new OptionSetValue(100000004),
        _ => null
    };
}

public class ServiceRepository : IServiceRepository
{
    private readonly ICrmClientFactory _crmFactory;
    private readonly INotificationsRepository _notificationsRepository;
    private readonly IPushNotificationAdapter _pushNotifications;
    private readonly ILocalizationService _localization;

    public ServiceRepository(ICrmClientFactory crmFactory, INotificationsRepository notificationsRepository,
        IPushNotificationAdapter pushNotifications, ILocalizationService localization)
    {
        _crmFactory = crmFactory;
        _notificationsRepository = notificationsRepository;
        _pushNotifications = pushNotifications;
        _localization = localization;
    }

    public Guid RegisterServiceRequest(Guid contactId, RegisterServiceModel request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var order = new Entity("new_zlecenieuslugi")
        {
            ["new_klient"] = new EntityReference("contact", contactId),
            ["new_typuslugi"] = new EntityReference("new_typuslugi", request.ServiceTypeId),
            ["new_opis"] = request.Description ?? string.Empty,
            ["new_adres"] = request.Address ?? string.Empty,
            ["statuscode"] = new OptionSetValue(1)
        };
        if (request.RealizationDate.HasValue) order["new_datarealizacji"] = request.RealizationDate.Value;
        return service.Create(order);
    }


    public List<PromotionRecipientModel> GetPromotionRecipients(Guid providerId, double radiusKilometers, int? maxRecipients = null)
    {
        var radius = Math.Max(0, radiusKilometers);
        var service = _crmFactory.CreateOrganizationService();
        var provider = service.Retrieve("contact", providerId, new ColumnSet("new_latgeo", "new_lnggeo"));
        if (!TryCoordinate(provider, "new_latgeo", out var providerLat) ||
            !TryCoordinate(provider, "new_lnggeo", out var providerLng))
            return new List<PromotionRecipientModel>();

        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid", "firstname", "lastname", "new_miejscowosc", "new_latgeo", "new_lnggeo"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("contactid", ConditionOperator.NotEqual, providerId),
                    new ConditionExpression("new_latgeo", ConditionOperator.NotNull),
                    new ConditionExpression("new_lnggeo", ConditionOperator.NotNull)
                }
            }
        };

        var results = new List<PromotionRecipientModel>();
        foreach (var contact in service.RetrieveMultiple(query).Entities)
        {
            if (!TryCoordinate(contact, "new_latgeo", out var lat) ||
                !TryCoordinate(contact, "new_lnggeo", out var lng))
                continue;
            var distance = DistanceKilometers(providerLat, providerLng, lat, lng);
            if (distance > radius) continue;
            var name = string.Join(" ", new[]
            {
                contact.GetAttributeValue<string>("firstname"),
                contact.GetAttributeValue<string>("lastname")
            }.Where(x => !string.IsNullOrWhiteSpace(x)));
            results.Add(new PromotionRecipientModel
            {
                id = contact.Id,
                displayName = name,
                city = contact.GetAttributeValue<EntityReference>("new_miejscowosc")?.Name ?? string.Empty,
                distanceKilometers = Math.Round(distance, 1)
            });
        }

        var ordered = results.OrderBy(x => x.distanceKilometers);
        return maxRecipients.HasValue && maxRecipients.Value > 0
            ? ordered.Take(maxRecipients.Value).ToList()
            : ordered.ToList();
    }

    public async Task SendServicePromotionNotificationsAsync(IDictionary<string, string> metadata, CultureInfo culture,
        CancellationToken cancellationToken = default)
    {
        if (metadata == null) throw new InvalidOperationException("Service promotion webhook metadata is missing.");
        string MetadataValue(string key) => metadata.TryGetValue(key, out var value) ? value : null;
        if (!Guid.TryParse(MetadataValue("provider_id"), out var providerId) ||
            !Guid.TryParse(MetadataValue("service_id"), out var serviceId) ||
            !double.TryParse(MetadataValue("radius_km"), NumberStyles.Float, CultureInfo.InvariantCulture, out var radiusKm) ||
            !DateTime.TryParse(MetadataValue("valid_until"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var validUntil))
            throw new InvalidOperationException("Service promotion webhook metadata is incomplete.");

        var description = MetadataValue("description") ?? string.Empty;
        int? maxRecipients = int.TryParse(MetadataValue("max_recipients"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var max) ? max : null;

        var service = _crmFactory.CreateOrganizationService();
        var provider = service.Retrieve("contact", providerId, new ColumnSet("firstname", "lastname"));
        var providerName = string.Join(" ", new[]
        {
            provider.GetAttributeValue<string>("firstname"),
            provider.GetAttributeValue<string>("lastname")
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var subject = service.Retrieve("subject", serviceId, new ColumnSet("title"));
        var languageCode = DictionariesRepository.GetLanguageOptionValue(culture);
        var translations = GetSubjectTranslations(service, languageCode);
        var serviceName = translations.TryGetValue(serviceId, out var translated)
            ? translated
            : subject.GetAttributeValue<string>("title");

        var recipients = GetPromotionRecipients(providerId, radiusKm, maxRecipients);
        if (recipients.Count == 0) return;

        var messageTemplate = _localization.GetString("PushServicePromotionMessageText", culture);
        var message = string.Format(CultureInfo.CurrentCulture, messageTemplate, providerName, serviceName, description);
        var promotionId = Guid.NewGuid();
        var payload = JsonConvert.SerializeObject(new PromotionPushPayload
        {
            promotionId = promotionId,
            serviceId = serviceId,
            serviceName = serviceName,
            providerContactId = providerId,
            providerName = providerName,
            description = description,
            validUntil = validUntil
        });

        foreach (var recipient in recipients)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var devices = _notificationsRepository.GetUserDeviceRegistrations(recipient.id);
            if (devices == null || devices.Count == 0) continue;
            await _pushNotifications.SendPushAsync(devices, message, PushActionType.ServicePromotion, payload, cancellationToken);
        }
    }

    private static bool TryCoordinate(Entity entity, string attribute, out double value)
    {
        value = 0;
        var raw = entity.Attributes.TryGetValue(attribute, out var stored) ? stored : null;
        if (raw is double d) { value = d; return true; }
        if (raw is decimal m) { value = (double)m; return true; }
        if (raw is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        { value = parsed; return true; }
        return false;
    }

    private static double DistanceKilometers(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadiusKm = 6371.0088;
        var dLat = DegreesToRadians(lat2 - lat1);
        var dLon = DegreesToRadians(lon2 - lon1);
        var a = Math.Pow(Math.Sin(dLat / 2), 2) +
                Math.Cos(DegreesToRadians(lat1)) * Math.Cos(DegreesToRadians(lat2)) *
                Math.Pow(Math.Sin(dLon / 2), 2);
        return earthRadiusKm * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180d;

    public OrderSummaryModel GetServiceRequest(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_zlecenieuslugiid", "new_name", "new_opis", "new_adres", "createdon", "new_datarealizacji", "statuscode", "new_poziomzadowolenia", "new_opinia", "new_oplacone"));
        return ClientOrderRepository.MapOrder(entity);
    }

    public ServiceProviderSummaryModel GetServiceProvider(Guid providerId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("account", providerId,
            new ColumnSet("accountid", "name", "description", "telephone1", "emailaddress1", "address1_line1", "address1_city", "address1_latitude", "address1_longitude"));
        return MapProvider(entity);
    }

    public List<OrderSummaryModel> GetServiceProviderOpinions(Guid providerId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_zlecenieuslugiid", "new_name", "new_opis", "createdon", "new_poziomzadowolenia", "new_opinia"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_uslugodawca", ConditionOperator.Equal, providerId),
                    new ConditionExpression("new_poziomzadowolenia", ConditionOperator.NotNull)
                }
            }
        };
        query.AddOrder("createdon", OrderType.Descending);
        return service.RetrieveMultiple(query).Entities.Select(ClientOrderRepository.MapOrder).ToList();
    }

    public List<ServiceProviderSummaryModel> GetServiceProviders(GetCompaniesModel request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("accountid", "name", "description", "telephone1", "emailaddress1", "address1_line1", "address1_city", "address1_latitude", "address1_longitude"),
            TopCount = 100
        };
        return service.RetrieveMultiple(query).Entities.Select(MapProvider).ToList();
    }


    public List<object> GetNearbyProviderMapPins(double latitude, double longitude, int radiusMeters)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
            Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180)
            return new List<object>();

        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("accountid", "name", "businesstypecode", "statecode"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("statecode", ConditionOperator.Equal, 0),
                    new ConditionExpression("businesstypecode", ConditionOperator.Equal, 100000001)
                }
            },
            TopCount = 500
        };
        var contact = query.AddLink("contact", "primarycontactid", "contactid", JoinOperator.Inner);
        contact.Columns = new ColumnSet("contactid", "new_latgeo", "new_lnggeo");
        contact.EntityAlias = "provider";
        var pins = new List<object>();
        foreach (var account in service.RetrieveMultiple(query).Entities)
        {
            var lat = ParseMapCoordinate(account.GetAttributeValue<AliasedValue>("provider.new_latgeo")?.Value);
            var lng = ParseMapCoordinate(account.GetAttributeValue<AliasedValue>("provider.new_lnggeo")?.Value);
            if (Math.Abs(lat) > 90 || Math.Abs(lng) > 180 || (Math.Abs(lat) < 0.0001 && Math.Abs(lng) < 0.0001)) continue;
            if (DistanceMeters(latitude, longitude, lat, lng) > Math.Clamp(radiusMeters, 100, 50000)) continue;
            pins.Add(new
            {
                id = account.GetAttributeValue<AliasedValue>("provider.contactid")?.Value is Guid id ? id.ToString() : string.Empty,
                serviceName = account.GetAttributeValue<string>("name") ?? "ServiceApp",
                lat,
                lng,
                openFrom = 0,
                openTo = 24
            });
        }
        return pins;
    }


    private static double ParseMapCoordinate(object raw)
    {
        if (raw is double d) return d;
        if (raw is decimal m) return (double)m;
        return double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) ? value : 0d;
    }

    private static double DistanceMeters(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6371008.8;
        var dLat = (lat2 - lat1) * Math.PI / 180d;
        var dLng = (lng2 - lng1) * Math.PI / 180d;
        var a = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Cos(lat1 * Math.PI / 180d) *
            Math.Cos(lat2 * Math.PI / 180d) * Math.Pow(Math.Sin(dLng / 2), 2);
        return r * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    public List<ServiceGroupModel> GetServicesGroups(CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var langCode = DictionariesRepository.GetLanguageOptionValue(culture);
        var rootId = new Guid("E43D2DF3-DA6D-E511-80EA-3863BB35AF60");

        var subjects = service.RetrieveMultiple(new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("parentsubject", ConditionOperator.Equal, rootId) }
            }
        }).Entities;

        var translations = GetSubjectTranslations(service, langCode);

        return subjects.Select(e => new ServiceGroupModel
        {
            serviceGroupId = e.Id,
            name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
        }).OrderBy(x => x.name).ToList();
    }

    public List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture)
    {
        if (!groupId.HasValue || groupId.Value == Guid.Empty)
            return new List<ServiceIdModel>();

        var service = _crmFactory.CreateOrganizationService();
        var langCode = DictionariesRepository.GetLanguageOptionValue(culture);

        var query = new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("parentsubject", ConditionOperator.Equal, groupId.Value) }
            }
        };

        var subjects = service.RetrieveMultiple(query).Entities;
        var translations = GetSubjectTranslations(service, langCode);

        return subjects.Select(e => new ServiceIdModel
        {
            id = e.Id,
            name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
        }).OrderBy(x => x.name).ToList();
    }

    private static Dictionary<Guid, string> GetSubjectTranslations(IOrganizationService service, int langCode)
    {
        var query = new QueryExpression("new_tematy_tlumaczenia")
        {
            ColumnSet = new ColumnSet("new_temat", "new_tlumaczenie"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_jezyk", ConditionOperator.Equal, langCode),
                    new ConditionExpression("new_temat", ConditionOperator.NotNull)
                }
            }
        };

        var dict = new Dictionary<Guid, string>();
        foreach (var e in service.RetrieveMultiple(query).Entities)
        {
            var refId = e.GetAttributeValue<EntityReference>("new_temat")?.Id;
            var text = e.GetAttributeValue<string>("new_tlumaczenie");
            if (refId.HasValue && !string.IsNullOrWhiteSpace(text))
                dict[refId.Value] = text;
        }
        return dict;
    }

    private static ServiceProviderSummaryModel MapProvider(Entity e) => new()
    {
        Id = e.Id,
        Name = e.GetAttributeValue<string>("name"),
        Description = e.GetAttributeValue<string>("description"),
        Phone = e.GetAttributeValue<string>("telephone1"),
        Email = e.GetAttributeValue<string>("emailaddress1"),
        Address = e.GetAttributeValue<string>("address1_line1"),
        City = e.GetAttributeValue<string>("address1_city"),
        Latitude = e.GetAttributeValue<double?>("address1_latitude"),
        Longitude = e.GetAttributeValue<double?>("address1_longitude")
    };
}

public sealed class OrderAcceptCostModel
{
    public decimal Price { get; set; }
    public string Currency { get; set; }
}

public class ProviderOrderRepository : IProviderOrderRepository
{
    private const int ActiveOrderInfoStatus = 1;
    private const int InactiveOrderInfoStatus = 100000000;
    private const int AcceptedOrderStatus = 1;
    private const int ClosedOrderStatus = 100000000;
    private const int DeletedOrderStatus = 100000001;
    private const int RejectedOrderStatus = 100000002;

    private readonly ICrmClientFactory _crmFactory;

    public ProviderOrderRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<OrderSummaryModel> GetAcceptedOrders(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return new List<OrderSummaryModel>();

        // Mirrors legacy GetAcceptedOrders: an order is accepted only when
        // assigned to this provider, active, and explicitly confirmed.
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, AcceptedOrderStatus),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true)
                }
            }
        };
        query.AddOrder("new_datarozpoczeciazlecenia", OrderType.Descending);
        return service.RetrieveMultiple(query).Entities.Select(ClientOrderRepository.MapOrder).ToList();
    }

    public List<OrderSummaryModel> GetPendingOrders(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return new List<OrderSummaryModel>();

        // The legacy pending list is sourced from active new_z dispatch records,
        // not from orders already assigned to the provider account.
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Distinct = true
        };
        var dispatch = query.AddLink("new_z", "new_zlecenieuslugiid", "new_informacjawysanadofirmid", JoinOperator.Inner);
        dispatch.LinkCriteria = new FilterExpression
        {
            Conditions =
            {
                new ConditionExpression("new_informacjawysanado", ConditionOperator.Equal, accountId.Value),
                new ConditionExpression("statuscode", ConditionOperator.Equal, ActiveOrderInfoStatus),
                new ConditionExpression("new_potwierdzenieprzyjecia", ConditionOperator.NotNull)
            }
        };
        var dispatchConfirmation = new FilterExpression(LogicalOperator.Or);
        dispatchConfirmation.AddCondition("new_potwierdzenieprzyjecia", ConditionOperator.Equal, false);
        var paymentStarted = new FilterExpression(LogicalOperator.And);
        paymentStarted.AddCondition("new_potwierdzenieprzyjecia", ConditionOperator.Equal, true);
        paymentStarted.AddCondition("new_rozpoczeta_platnosc", ConditionOperator.Equal, true);
        dispatchConfirmation.AddFilter(paymentStarted);
        dispatch.LinkCriteria.AddFilter(dispatchConfirmation);
        query.Criteria.AddCondition("statuscode", ConditionOperator.Equal, AcceptedOrderStatus);
        query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, false);
        query.AddOrder("new_datarozpoczeciazlecenia", OrderType.Descending);

        return service.RetrieveMultiple(query).Entities.Select(ClientOrderRepository.MapOrder).ToList();
    }

    public List<OrderSummaryModel> GetProviderOrders(Guid contactId, int statusCode)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return new List<OrderSummaryModel>();

        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, statusCode)
                }
            },
            TopCount = 50
        };
        query.AddOrder("createdon", OrderType.Descending);
        return service.RetrieveMultiple(query).Entities.Select(ClientOrderRepository.MapOrder).ToList();
    }

    public OrderSummaryModel GetAcceptedOrderDetails(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return null;

        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_zlecenieuslugiid", ConditionOperator.Equal, orderId),
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, AcceptedOrderStatus),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true)
                }
            }
        };
        var entity = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        return entity == null ? null : ClientOrderRepository.MapOrder(entity);
    }

    public OrderSummaryModel GetPendingOrderDetails(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return null;

        var dispatchQuery = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_zid", "new_potwierdzenieprzyjecia"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_informacjawysanado", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, ActiveOrderInfoStatus)
                }
            }
        };
        var dispatch = service.RetrieveMultiple(dispatchQuery).Entities.FirstOrDefault();
        if (dispatch == null) return null;

        var dispatchConfirmed = dispatch.GetAttributeValue<bool?>("new_potwierdzenieprzyjecia");
        if (!dispatchConfirmed.HasValue) return null;

        var orderQuery = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_zlecenieuslugiid", ConditionOperator.Equal, orderId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, AcceptedOrderStatus),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, false)
                }
            }
        };
        if (dispatchConfirmed == true)
            orderQuery.Criteria.AddCondition("new_rozpoczeta_platnosc", ConditionOperator.Equal, true);

        var entity = service.RetrieveMultiple(orderQuery).Entities.FirstOrDefault();
        return entity == null ? null : ClientOrderRepository.MapOrder(entity);
    }

    public BaseOperationResult AcceptOrder(Guid contactId, Guid orderId)
    {
        if (contactId == Guid.Empty || orderId == Guid.Empty) return ProviderOperationFailure();
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return ProviderOperationFailure();

        var dispatch = service.RetrieveMultiple(new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_zid", "statuscode", "new_potwierdzenieprzyjecia", "new_osobazglaszajaca"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_informacjawysanado", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId)
                }
            }
        }).Entities.FirstOrDefault();
        var order = service.RetrieveMultiple(new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("statuscode", "new_potwierdzenieprzyjeciazlecenia", "new_firmaprzyjmujacazlecenie", "new_panstwo"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_zlecenieuslugiid", ConditionOperator.Equal, orderId) }
            }
        }).Entities.FirstOrDefault();

        if (dispatch == null || order == null) return ProviderOperationFailure();
        if (dispatch.GetAttributeValue<OptionSetValue>("statuscode")?.Value == InactiveOrderInfoStatus)
            return ProviderOperationFailure();
        if (dispatch.GetAttributeValue<bool?>("new_potwierdzenieprzyjecia") == true ||
            order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true)
            return ProviderOperationFailure();

        var orderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (orderStatus == ClosedOrderStatus || orderStatus == DeletedOrderStatus || orderStatus == RejectedOrderStatus)
            return ProviderOperationFailure();

        // Refresh the two records immediately before the transaction and use
        // Dataverse optimistic concurrency on the order. Only one provider can
        // win the acceptance race for a given order.
        dispatch = service.Retrieve("new_z", dispatch.Id, new ColumnSet("new_potwierdzenieprzyjecia", "statuscode"));
        order = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("statuscode", "new_potwierdzenieprzyjeciazlecenia", "new_firmaprzyjmujacazlecenie"));
        var refreshedOrderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        var refreshedAssignedAccountId = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie")?.Id;
        if (dispatch.GetAttributeValue<OptionSetValue>("statuscode")?.Value == InactiveOrderInfoStatus ||
            dispatch.GetAttributeValue<bool?>("new_potwierdzenieprzyjecia") == true ||
            order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true ||
            refreshedOrderStatus == ClosedOrderStatus || refreshedOrderStatus == DeletedOrderStatus ||
            refreshedOrderStatus == RejectedOrderStatus ||
            (refreshedAssignedAccountId.HasValue && refreshedAssignedAccountId.Value != accountId.Value))
            return ProviderOperationFailure();

        var dispatchUpdate = new Entity("new_z", dispatch.Id)
        {
            RowVersion = dispatch.RowVersion,
            ["new_potwierdzenieprzyjecia"] = true
        };
        var orderUpdate = new Entity("new_zlecenieuslugi", orderId)
        {
            RowVersion = order.RowVersion,
            ["new_firmaprzyjmujacazlecenie"] = new EntityReference("account", accountId.Value),
            ["new_rozpoczeta_platnosc"] = true,
            ["new_potwierdzenieprzyjeciazlecenia"] = true
        };

        // Mirror legacy behavior: close all competing, not-yet-confirmed dispatch records.
        var competingCriteria = new FilterExpression(LogicalOperator.And);
        competingCriteria.AddCondition("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId);
        competingCriteria.AddCondition("statuscode", ConditionOperator.NotEqual, InactiveOrderInfoStatus);
        var notConfirmed = new FilterExpression(LogicalOperator.Or);
        notConfirmed.AddCondition("new_potwierdzenieprzyjecia", ConditionOperator.Null);
        notConfirmed.AddCondition("new_potwierdzenieprzyjecia", ConditionOperator.Equal, false);
        competingCriteria.AddFilter(notConfirmed);
        var competing = service.RetrieveMultiple(new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_zid"),
            Criteria = competingCriteria
        }).Entities;

        var requests = new OrganizationRequestCollection
        {
            new Microsoft.Xrm.Sdk.Messages.UpdateRequest { Target = dispatchUpdate, ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches },
            new Microsoft.Xrm.Sdk.Messages.UpdateRequest { Target = orderUpdate, ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches }
        };
        foreach (var item in competing)
            if (item.Id != dispatch.Id)
                requests.Add(new Microsoft.Xrm.Sdk.Messages.UpdateRequest
                {
                    Target = new Entity("new_z", item.Id) { ["statuscode"] = new OptionSetValue(InactiveOrderInfoStatus) }
                });

        try
        {
            service.Execute(new Microsoft.Xrm.Sdk.Messages.ExecuteTransactionRequest
            {
                Requests = requests,
                ReturnResponses = false
            });
        }
        catch
        {
            // A stale row version means another provider won the acceptance race.
            // Any other CRM failure also remains fail-closed.
            return ProviderOperationFailure();
        }

        var clientContactId = dispatch.GetAttributeValue<EntityReference>("new_osobazglaszajaca")?.Id;
        return new BaseOperationResult(true, new RoyalApps.Areas.API.Models.ErrorMessage
        {
            Message = clientContactId?.ToString() ?? string.Empty
        });
    }

    public BaseOperationResult RejectOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return ProviderOperationFailure();

        var dispatchQuery = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_zid", "statuscode"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_informacjawysanado", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId)
                }
            }
        };
        var dispatch = service.RetrieveMultiple(dispatchQuery).Entities.FirstOrDefault();
        if (dispatch == null || dispatch.GetAttributeValue<OptionSetValue>("statuscode")?.Value == InactiveOrderInfoStatus)
            return ProviderOperationFailure();

        var order = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet("statuscode"));
        var orderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (orderStatus == ClosedOrderStatus || orderStatus == DeletedOrderStatus || orderStatus == RejectedOrderStatus)
            return ProviderOperationFailure();

        service.Update(new Entity("new_z", dispatch.Id)
        {
            ["statuscode"] = new OptionSetValue(InactiveOrderInfoStatus)
        });

        var activeOffers = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_zid"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId),
                    new ConditionExpression("statuscode", ConditionOperator.NotEqual, InactiveOrderInfoStatus)
                }
            }
        };
        if (!service.RetrieveMultiple(activeOffers).Entities.Any())
            service.Update(new Entity("new_zlecenieuslugi", orderId)
            {
                ["statuscode"] = new OptionSetValue(RejectedOrderStatus)
            });

        return new BaseOperationResult(true);
    }

    public BaseOperationResult MarkOrderAsPaid(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return ProviderOperationFailure();

        var orderQuery = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_firmaprzyjmujacazlecenie", "new_potwierdzenieprzyjeciazlecenia"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_zlecenieuslugiid", ConditionOperator.Equal, orderId),
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true)
                }
            }
        };
        if (!service.RetrieveMultiple(orderQuery).Entities.Any()) return ProviderOperationFailure();

        // This legacy-named action is not proof of payment. Keep it fail-closed
        // until the Stripe/PIX verification result is wired into this operation.
        return new BaseOperationResult(false, new RoyalApps.Areas.API.Models.ErrorMessage
        {
            Code = "provider_payment_verification_required",
            Message = "A verified Stripe or PIX payment is required before marking this order as paid."
        });
    }


    public Guid? GetOrderClientContactId(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var order = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet("new_uslugazleconaprzez"));
        return order.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id;
    }


    public List<ArrivalOrderModel> GetArrivalOrders(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return new List<ArrivalOrderModel>();

        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_latgeo", "new_lnggeo", "new_datarozpoczeciazlecenia", "new_datazakonczeniazlecenia", "statuscode", "new_potwierdzenieprzyjeciazlecenia"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, AcceptedOrderStatus),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true)
                }
            },
            TopCount = 100
        };
        query.AddOrder("new_datarozpoczeciazlecenia", OrderType.Ascending);
        return service.RetrieveMultiple(query).Entities.Select(e =>
        {
            var lat = ParseCrmCoordinate(e.GetAttributeValue<object>("new_latgeo"));
            var lng = ParseCrmCoordinate(e.GetAttributeValue<object>("new_lnggeo"));
            var start = e.GetAttributeValue<DateTime?>("new_datarozpoczeciazlecenia");
            var end = e.GetAttributeValue<DateTime?>("new_datazakonczeniazlecenia");
            return new ArrivalOrderModel
            {
                id = e.Id,
                latitude = lat,
                longitude = lng,
                active = true,
                dayStartUtc = start.HasValue ? DateTime.SpecifyKind(start.Value, DateTimeKind.Utc) : null,
                dayEndUtc = end.HasValue ? DateTime.SpecifyKind(end.Value, DateTimeKind.Utc) : null,
                appointmentUtc = start.HasValue ? DateTime.SpecifyKind(start.Value, DateTimeKind.Utc) : null
            };
        }).Where(x => Math.Abs(x.latitude) <= 90 && Math.Abs(x.longitude) <= 180 &&
                      (Math.Abs(x.latitude) > 0.0001 || Math.Abs(x.longitude) > 0.0001)).ToList();
    }

    public bool IsActiveAcceptedOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return false;
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_zlecenieuslugiid"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_zlecenieuslugiid", ConditionOperator.Equal, orderId),
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, AcceptedOrderStatus),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true)
                }
            }
        };
        return service.RetrieveMultiple(query).Entities.Count > 0;
    }

    private static double ParseCrmCoordinate(object raw)
    {
        if (raw is double d) return d;
        if (raw is decimal m) return (double)m;
        return double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) ? value : 0d;
    }

    public AcceptanceOrderStateModel GetAcceptanceState(Guid contactId, Guid orderId)
    {
        if (contactId == Guid.Empty || orderId == Guid.Empty) return new AcceptanceOrderStateModel();
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return new AcceptanceOrderStateModel();

        var order = service.RetrieveMultiple(new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_firmaprzyjmujacazlecenie", "new_potwierdzenieprzyjeciazlecenia", "statuscode", "new_panstwo"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_zlecenieuslugiid", ConditionOperator.Equal, orderId) }
            }
        }).Entities.FirstOrDefault();
        if (order == null) return new AcceptanceOrderStateModel();

        var country = order.GetAttributeValue<EntityReference>("new_panstwo");
        var dispatch = service.RetrieveMultiple(new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("statuscode", "new_potwierdzenieprzyjecia"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_informacjawysanado", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId)
                }
            }
        }).Entities.FirstOrDefault();

        var assigned = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie")?.Id == accountId.Value;
        var dispatchConfirmed = dispatch?.GetAttributeValue<bool?>("new_potwierdzenieprzyjecia") == true;
        var orderConfirmed = order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true;
        var alreadyAccepted = assigned && (dispatchConfirmed || orderConfirmed);
        var orderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        var dispatchStatus = dispatch?.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        var contact = service.Retrieve("contact", contactId, new ColumnSet("new_oplatazaprzyjeciezlecenia"));
        var providerRequiresFee = contact.GetAttributeValue<bool?>("new_oplatazaprzyjeciezlecenia") == true;
        var countryRequiresFee = false;
        if (country != null)
        {
            var countryEntity = service.Retrieve("new_panstwo", country.Id, new ColumnSet("new_servicefee"));
            countryRequiresFee = countryEntity.GetAttributeValue<bool?>("new_servicefee") == true;
        }

        return new AcceptanceOrderStateModel
        {
            Found = true,
            AccountId = accountId.Value,
            CountryName = country?.Name,
            AlreadyAccepted = alreadyAccepted,
            BelongsToProvider = dispatch != null || assigned,
            IsInactive = !alreadyAccepted && dispatchStatus == InactiveOrderInfoStatus,
            IsUnavailable = !alreadyAccepted && (orderStatus == ClosedOrderStatus ||
                orderStatus == DeletedOrderStatus || orderStatus == RejectedOrderStatus),
            PaymentRequired = providerRequiresFee && countryRequiresFee
        };
    }

    public OrderAcceptCostModel GetOrderAcceptCost(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue) return null;

        var account = service.Retrieve("account", accountId.Value, new ColumnSet("new_cennik"));
        var priceList = account.GetAttributeValue<EntityReference>("new_cennik");
        if (priceList == null) return null;

        var query = new QueryExpression("productpricelevel")
        {
            ColumnSet = new ColumnSet("amount"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("pricelevelid", ConditionOperator.Equal, priceList.Id) }
            }
        };
        var product = query.AddLink("product", "productid", "productid", JoinOperator.Inner);
        product.Columns = new ColumnSet("name");
        product.EntityAlias = "acceptanceProduct";
        var currency = query.AddLink("transactioncurrency", "transactioncurrencyid", "transactioncurrencyid", JoinOperator.Inner);
        currency.Columns = new ColumnSet("isocurrencycode");
        currency.EntityAlias = "acceptanceCurrency";

        var rows = service.RetrieveMultiple(query).Entities;
        foreach (var row in rows)
        {
            var productName = row.GetAttributeValue<AliasedValue>("acceptanceProduct.name")?.Value as string;
            if (!string.Equals(productName, "Akceptacja zlecenia usługi", StringComparison.Ordinal))
                continue;

            var amount = row.GetAttributeValue<Money>("amount")?.Value;
            var currencyCode = row.GetAttributeValue<AliasedValue>("acceptanceCurrency.isocurrencycode")?.Value as string;
            if (!amount.HasValue || string.IsNullOrWhiteSpace(currencyCode)) return null;

            // Legacy mobile contract expresses the fee in minor currency units.
            return new OrderAcceptCostModel
            {
                Price = Math.Round(amount.Value, 2) * 100m,
                Currency = currencyCode
            };
        }

        return null;
    }

    private static Guid? ResolveProviderAccountId(IOrganizationService service, Guid contactId)
    {
        if (contactId == Guid.Empty) return null;
        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("accountid"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("primarycontactid", ConditionOperator.Equal, contactId) }
            }
        };
        return service.RetrieveMultiple(query).Entities.FirstOrDefault()?.Id;
    }

    private static BaseOperationResult ProviderOperationFailure() =>
        new(false, new RoyalApps.Areas.API.Models.ErrorMessage
        {
            Code = "provider_order_not_available",
            Message = "The order is not available to this provider."
        });
}
