using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface IClientOrderRepository
{
    List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode);
    BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request);
    BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request);
    BaseOperationResult CloseOrder(Guid contactId, Guid orderId);
    BaseOperationResult DeletePendingOrder(Guid contactId, Guid orderId);
}

public interface IServiceRepository
{
    Guid RegisterServiceRequest(Guid contactId, RegisterServiceModel request);
    OrderSummaryModel GetServiceRequest(Guid orderId);
    ServiceProviderSummaryModel GetServiceProvider(Guid providerId);
    List<OrderSummaryModel> GetServiceProviderOpinions(Guid providerId);
    List<ServiceProviderSummaryModel> GetServiceProviders(Guid contactId, GetCompaniesModel request);
    List<ServiceGroupModel> GetServicesGroups(CultureInfo culture);
    List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture);
}

public interface IProviderOrderRepository
{
    List<OrderSummaryModel> GetProviderOrders(Guid accountId, int infoStatusCode);
    OrderSummaryModel GetOrderDetails(Guid orderId);
    BaseOperationResult AcceptOrder(Guid accountId, Guid orderId);
    BaseOperationResult RejectOrder(Guid accountId, Guid orderId);
    BaseOperationResult MarkOrderAsPaid(Guid orderId);
    decimal GetOrderAcceptCost(Guid accountId);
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
    private readonly IConfiguration _configuration;

    public ServiceRepository(ICrmClientFactory crmFactory, IConfiguration configuration)
    {
        _crmFactory = crmFactory;
        _configuration = configuration;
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

    public List<ServiceProviderSummaryModel> GetServiceProviders(Guid contactId, GetCompaniesModel request)
    {
        if (request?.ServiceTypeId == null || request.ServiceTypeId == Guid.Empty)
            return new List<ServiceProviderSummaryModel>();

        var service = _crmFactory.CreateOrganizationService();
        if (!request.Latitude.HasValue || !request.Longitude.HasValue)
        {
            if (string.Equals(request.PlaceType, "100000001", StringComparison.Ordinal))
            {
                // "My address" is the authenticated CRM contact's saved address.
                var contact = service.Retrieve("contact", contactId,
                    new ColumnSet("new_latgeo", "new_lnggeo"));
                request.Latitude = ReadCoordinate(contact, "new_latgeo");
                request.Longitude = ReadCoordinate(contact, "new_lnggeo");
            }
            else if (string.Equals(request.PlaceType, "100000000", StringComparison.Ordinal))
            {
                // User-entered street addresses arrive as address fields in the
                // legacy mobile DTO; geocode them before distance filtering.
                var coordinates = ResolveAddressCoordinates(request);
                if (coordinates.HasValue)
                {
                    request.Latitude = coordinates.Value.Latitude;
                    request.Longitude = coordinates.Value.Longitude;
                }
            }
        }

        if (!request.Latitude.HasValue || !request.Longitude.HasValue
            || request.Latitude.Value < -90 || request.Latitude.Value > 90
            || request.Longitude.Value < -180 || request.Longitude.Value > 180)
            return new List<ServiceProviderSummaryModel>();

        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet(
                "accountid", "name", "description", "telephone1", "emailaddress1",
                "address1_line1", "address1_city", "new_ulica", "new_numerbudynku",
                "new_kodpocztowy", "new_pastwo", "primarycontactid",
                "new_obszardzialalnosci", "customertypecode"),
            Criteria = new FilterExpression(LogicalOperator.And)
        };

        // Only registered service-provider accounts that explicitly provide
        // the selected Dynamics subject are eligible.
        query.Criteria.AddCondition("customertypecode", ConditionOperator.Equal, 100000001);
        var providedService = query.AddLink(
            "new_swiadczona_usuga", "accountid", "new_klient", JoinOperator.Inner);
        providedService.LinkCriteria.AddCondition(
            "new_swiadczona_usluga", ConditionOperator.Equal, request.ServiceTypeId.Value);
        query.Distinct = true;

        var radiusByOption = new Dictionary<int, double>
        {
            [100000000] = 1d,
            [100000001] = 2d,
            [100000002] = 5d,
            [100000003] = 10d,
            [100000004] = 20d,
            [100000005] = 50d,
            [100000006] = 100d,
            [100000007] = 200d,
            [100000008] = 500d,
            [100000009] = 1000d,
            [100000010] = 2000d,
            [100000011] = 5000d,
            [100000012] = 10000d
        };

        var originLat = request.Latitude.Value;
        var originLng = request.Longitude.Value;
        var results = new List<ServiceProviderSummaryModel>();
        var providerAccounts = service.RetrieveMultiple(query).Entities;
        var primaryContactIds = providerAccounts
            .Select(account => account.GetAttributeValue<EntityReference>("primarycontactid")?.Id)
            .Where(id => id.HasValue)
            .Select(id => id.Value)
            .Distinct()
            .ToArray();

        var contactsById = new Dictionary<Guid, Entity>();
        if (primaryContactIds.Length > 0)
        {
            var contactQuery = new QueryExpression("contact")
            {
                ColumnSet = new ColumnSet("new_latgeo", "new_lnggeo"),
                Criteria = new FilterExpression(LogicalOperator.And)
            };
            contactQuery.Criteria.AddCondition("contactid", ConditionOperator.In,
                primaryContactIds.Cast<object>().ToArray());
            foreach (var contact in service.RetrieveMultiple(contactQuery).Entities)
                contactsById[contact.Id] = contact;
        }

        foreach (var account in providerAccounts)
        {
            var primaryContact = account.GetAttributeValue<EntityReference>("primarycontactid");
            if (primaryContact == null || !contactsById.TryGetValue(primaryContact.Id, out var contact))
                continue;

            var lat = ReadCoordinate(contact, "new_latgeo");
            var lng = ReadCoordinate(contact, "new_lnggeo");
            if (!lat.HasValue || !lng.HasValue
                || lat.Value < -90 || lat.Value > 90
                || lng.Value < -180 || lng.Value > 180)
                continue;

            var radiusOption = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
            if (!radiusOption.HasValue || !radiusByOption.TryGetValue(radiusOption.Value, out var providerRadiusKm))
                continue;

            var distanceKm = DistanceKm(originLat, originLng, lat.Value, lng.Value);
            var allowedRadiusKm = request.RadiusKm.HasValue && request.RadiusKm.Value > 0
                ? Math.Min(providerRadiusKm, request.RadiusKm.Value)
                : providerRadiusKm;
            if (distanceKm > allowedRadiusKm) continue;

            results.Add(new ServiceProviderSummaryModel
            {
                // Provider details and order records use the CRM account ID.
                Id = account.Id,
                Name = account.GetAttributeValue<string>("name"),
                Description = account.GetAttributeValue<string>("description"),
                Phone = account.GetAttributeValue<string>("telephone1"),
                Email = account.GetAttributeValue<string>("emailaddress1"),
                Address = account.GetAttributeValue<string>("address1_line1"),
                City = account.GetAttributeValue<string>("address1_city"),
                Latitude = lat.Value,
                Longitude = lng.Value,
                AverageRating = 0,
                Street = account.GetAttributeValue<EntityReference>("new_ulica")?.Name
                    ?? account.GetAttributeValue<string>("address1_line1"),
                StreetNr = account.GetAttributeValue<EntityReference>("new_numerbudynku")?.Name,
                PostalCode = account.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Name,
                Country = account.GetAttributeValue<EntityReference>("new_pastwo")?.Name,
                BusinessArea = radiusOption.Value,
                BusinessAreaValue = providerRadiusKm.ToString(CultureInfo.InvariantCulture) + " km",
                RatingsNumber = 0,
                Rating = 0,
                Lat = lat.Value,
                Lng = lng.Value,
                Distance = (int)Math.Round(distanceKm * 1000d, 0)
            });
        }

        return results
            .OrderBy(x => DistanceKm(originLat, originLng, x.Latitude.Value, x.Longitude.Value))
            .ToList();
    }

    private (double Latitude, double Longitude)? ResolveAddressCoordinates(GetCompaniesModel request)
    {
        var apiKey = _configuration["GoogleAPIkey"]
            ?? _configuration["Google:ApiKey"]
            ?? Environment.GetEnvironmentVariable("GoogleAPIkey");
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var address = string.Join(", ", new[]
        {
            string.Join(" ", new[] { request.Street, request.Number }.Where(x => !string.IsNullOrWhiteSpace(x))),
            request.PostalCode,
            request.City
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (string.IsNullOrWhiteSpace(address)) return null;

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var url = "https://maps.googleapis.com/maps/api/geocode/json?address="
                + Uri.EscapeDataString(address) + "&key=" + Uri.EscapeDataString(apiKey);
            var json = client.GetStringAsync(url).GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("status", out var status)
                || status.GetString() != "OK"
                || !document.RootElement.TryGetProperty("results", out var results)
                || results.GetArrayLength() == 0)
                return null;

            var location = results[0].GetProperty("geometry").GetProperty("location");
            return (location.GetProperty("lat").GetDouble(), location.GetProperty("lng").GetDouble());
        }
        catch
        {
            return null;
        }
    }

    private static double? ReadCoordinate(Entity entity, string attributeName)
    {
        if (entity == null || !entity.Attributes.TryGetValue(attributeName, out var raw) || raw == null)
            return null;

        if (raw is double doubleValue) return doubleValue;
        if (raw is decimal decimalValue) return (double)decimalValue;
        if (raw is int intValue) return intValue;
        if (raw is long longValue) return longValue;

        var text = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;

        // CRM values in older records may be stored as strings using either
        // decimal separator. Coordinates never use a thousands separator.
        text = text.Replace(',', '.');
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : (double?)null;
    }

    private static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double earthRadiusKm = 6371.0088;
        var dLat = (latitude2 - latitude1) * Math.PI / 180d;
        var dLng = (longitude2 - longitude1) * Math.PI / 180d;
        var a = Math.Pow(Math.Sin(dLat / 2d), 2d)
            + Math.Cos(latitude1 * Math.PI / 180d)
            * Math.Cos(latitude2 * Math.PI / 180d)
            * Math.Pow(Math.Sin(dLng / 2d), 2d);
        return earthRadiusKm * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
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

public class ProviderOrderRepository : IProviderOrderRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public ProviderOrderRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<OrderSummaryModel> GetProviderOrders(Guid contactId, int statusCode)
    {
        var service = _crmFactory.CreateOrganizationService();
        var acctQuery = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("accountid"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("primarycontactid", ConditionOperator.Equal, contactId) }
            }
        };
        var acct = service.RetrieveMultiple(acctQuery).Entities.FirstOrDefault();
        var filterAccountId = acct != null ? acct.Id : contactId;

        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, filterAccountId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, statusCode)
                }
            },
            TopCount = 50
        };
        query.AddOrder("createdon", OrderType.Descending);
        return service.RetrieveMultiple(query).Entities.Select(ClientOrderRepository.MapOrder).ToList();
    }

    public OrderSummaryModel GetOrderDetails(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet(true));
        return ClientOrderRepository.MapOrder(entity);
    }

    public BaseOperationResult AcceptOrder(Guid accountId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_uslugodawca"] = new EntityReference("account", accountId),
            ["statuscode"] = new OptionSetValue(1)
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult RejectOrder(Guid accountId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["statuscode"] = new OptionSetValue(100000002) // Rejected
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult MarkOrderAsPaid(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_oplacone"] = true
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public decimal GetOrderAcceptCost(Guid accountId) => 0m;
}
