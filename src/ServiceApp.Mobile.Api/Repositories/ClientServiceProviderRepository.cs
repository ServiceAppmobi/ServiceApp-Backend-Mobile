using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface IClientOrderRepository
{
    List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode, bool? accepted = null);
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
    List<ServiceProviderSummaryModel> GetServiceProviders(GetCompaniesModel request);
    List<ServiceGroupModel> GetServicesGroups(CultureInfo culture);
    List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture);
}

public interface IProviderOrderRepository
{
    List<OrderSummaryModel> GetProviderOrders(Guid accountId, int infoStatusCode, bool? accepted = null);
    OrderSummaryModel GetOrderDetails(Guid orderId);
    BaseOperationResult AcceptOrder(Guid accountId, Guid orderId);
    BaseOperationResult RejectOrder(Guid accountId, Guid orderId);
    BaseOperationResult MarkOrderAsPaid(Guid contactId, Guid orderId);
    OrderAcceptCost GetOrderAcceptCost(Guid contactId);
}

public class ClientOrderRepository : IClientOrderRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public ClientOrderRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode, bool? accepted = null)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("statuscode", ConditionOperator.Equal, statusCode)
                },
                Filters =
                {
                    new FilterExpression(LogicalOperator.Or)
                    {
                        Conditions =
                        {
                            new ConditionExpression("new_klient", ConditionOperator.Equal, contactId),
                            new ConditionExpression("new_uslugazleconaprzez", ConditionOperator.Equal, contactId)
                        }
                    }
                }
            },
            TopCount = 50
        };
        if (accepted.HasValue)
            query.Criteria.AddCondition("new_uslugodawca", accepted.Value ? ConditionOperator.NotNull : ConditionOperator.Null);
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
        var serviceRef = e.GetAttributeValue<EntityReference>("new_rodzajuslugi") ?? e.GetAttributeValue<EntityReference>("new_typuslugi");
        var providerRef = e.GetAttributeValue<EntityReference>("new_uslugodawca") ?? e.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        var countryRef = e.GetAttributeValue<EntityReference>("new_panstwo");
        var startDt = e.GetAttributeValue<DateTime?>("new_datarozpoczeciazlecenia") ?? e.GetAttributeValue<DateTime?>("new_datarealizacji");
        var endDt = e.GetAttributeValue<DateTime?>("new_datazakonczeniazlecenia");
        var closedDt = e.GetAttributeValue<DateTime?>("new_datazamknieciazlecenia");
        var street = e.GetAttributeValue<string>("new_ulica");
        var fullAddress = e.GetAttributeValue<string>("new_adres");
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
            Address = !string.IsNullOrWhiteSpace(fullAddress) ? fullAddress : $"{street} {number}, {city}".Trim(' ', ','),
            Description = e.GetAttributeValue<string>("new_opis"),
            IsPaid = e.GetAttributeValue<bool?>("new_oplacone") == true,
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

    public ServiceRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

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

    public List<ServiceProviderSummaryModel> GetServiceProviders(GetCompaniesModel request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("accountid", "name", "description", "telephone1", "emailaddress1", "address1_line1", "address1_city", "address1_latitude", "address1_longitude"),
            TopCount = 100
        };
        var providers = service.RetrieveMultiple(query).Entities.Select(MapProvider).ToList();

        // The Android/iOS request supplies coordinates and an optional radius.
        // Apply the radius only when the caller supplied a complete location.
        if (request?.Latitude is double latitude && double.IsFinite(latitude) && latitude is >= -90 and <= 90 &&
            request.Longitude is double longitude && double.IsFinite(longitude) && longitude is >= -180 and <= 180 &&
            request.RadiusKm is double radiusKm && double.IsFinite(radiusKm) && radiusKm > 0 && radiusKm <= 1000)
        {
            providers = providers
                .Where(p => p.Latitude.HasValue && p.Longitude.HasValue &&
                    DistanceKm(latitude, longitude, p.Latitude.Value, p.Longitude.Value) <= radiusKm)
                .ToList();
        }

        return providers;
    }

    private static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadiusKm = 6371.0088;
        static double ToRadians(double degrees) => degrees * Math.PI / 180d;
        var dLat = ToRadians(lat2 - lat1);
        var dLon = ToRadians(lon2 - lon1);
        var a = Math.Pow(Math.Sin(dLat / 2), 2) +
                Math.Cos(ToRadians(lat1)) * Math.Cos(ToRadians(lat2)) *
                Math.Pow(Math.Sin(dLon / 2), 2);
        var boundedA = Math.Clamp(a, 0d, 1d);
        return earthRadiusKm * 2 * Math.Atan2(Math.Sqrt(boundedA), Math.Sqrt(1 - boundedA));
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

    private static Guid? ResolveProviderAccountId(IOrganizationService service, Guid contactId)
    {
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

    private static BaseOperationResult Failure(string code, string message) =>
        new(false, new ErrorMessage { Code = code, Message = message });

    public List<OrderSummaryModel> GetProviderOrders(Guid contactId, int statusCode, bool? accepted = null)
    {
        var service = _crmFactory.CreateOrganizationService();
        var filterAccountId = ResolveProviderAccountId(service, contactId) ?? contactId;

        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    // This field targets the provider account for the request.
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, filterAccountId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, statusCode)
                }
            },
            TopCount = 50
        };
        // new_uslugodawca is set by AcceptOrder; it distinguishes the accepted
        // state from a request targeted to this provider but not yet accepted.
        if (accepted == true)
            query.Criteria.AddCondition("new_uslugodawca", ConditionOperator.Equal, filterAccountId);
        else if (accepted == false)
            query.Criteria.AddCondition("new_uslugodawca", ConditionOperator.Null);
        query.AddOrder("createdon", OrderType.Descending);
        return service.RetrieveMultiple(query).Entities.Select(ClientOrderRepository.MapOrder).ToList();
    }

    public OrderSummaryModel GetOrderDetails(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet(true));
        return ClientOrderRepository.MapOrder(entity);
    }

    public BaseOperationResult AcceptOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();

        // The authenticated provider mapping stores the CRM contact id in UserIdCrm.
        // Resolve its related account before writing the account lookup on the order.
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return Failure("501", "The provider CRM account could not be resolved.");

        var current = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_firmaprzyjmujacazlecenie", "new_uslugodawca", "statuscode"));
        var targetedProvider = current.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        if (targetedProvider?.Id != accountId.Value ||
            current.GetAttributeValue<EntityReference>("new_uslugodawca") != null ||
            current.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1)
            return Failure("409", "This request is no longer available for acceptance.");

        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_uslugodawca"] = new EntityReference("account", accountId.Value),
            ["statuscode"] = new OptionSetValue(1)
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult RejectOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return Failure("501", "The provider CRM account could not be resolved.");

        var current = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_firmaprzyjmujacazlecenie", "new_uslugodawca", "statuscode"));
        if (current.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie")?.Id != accountId.Value ||
            current.GetAttributeValue<EntityReference>("new_uslugodawca") != null ||
            current.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1)
            return Failure("409", "This request is not pending for this provider.");

        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["statuscode"] = new OptionSetValue(100000002) // Rejected
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult MarkOrderAsPaid(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return Failure("501", "The provider CRM account could not be resolved.");

        var current = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet("new_uslugodawca"));
        if (current.GetAttributeValue<EntityReference>("new_uslugodawca")?.Id != accountId.Value)
            return Failure("409", "This order is not assigned to this provider.");

        var entity = new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_oplacone"] = true
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public OrderAcceptCost GetOrderAcceptCost(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return null;

        var account = service.Retrieve("account", accountId.Value, new ColumnSet("new_cennik"));
        var priceList = account.GetAttributeValue<EntityReference>("new_cennik");
        if (priceList == null)
            return null;

        var priceLevels = service.RetrieveMultiple(new QueryExpression("productpricelevel")
        {
            ColumnSet = new ColumnSet("amount", "productid", "transactioncurrencyid"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("pricelevelid", ConditionOperator.Equal, priceList.Id),
                    new ConditionExpression("productid", ConditionOperator.NotNull)
                }
            },
            TopCount = 100
        }).Entities;

        foreach (var level in priceLevels)
        {
            var productRef = level.GetAttributeValue<EntityReference>("productid");
            if (productRef == null) continue;
            var product = service.Retrieve("product", productRef.Id, new ColumnSet("name"));
            if (!string.Equals(product.GetAttributeValue<string>("name"), "Akceptacja zlecenia usługi", StringComparison.Ordinal))
                continue;

            var amount = level.GetAttributeValue<Money>("amount")?.Value;
            var currencyRef = level.GetAttributeValue<EntityReference>("transactioncurrencyid");
            if (!amount.HasValue || currencyRef == null)
                return null;

            var currency = service.Retrieve("transactioncurrency", currencyRef.Id, new ColumnSet("isocurrencycode"))
                .GetAttributeValue<string>("isocurrencycode");
            if (string.IsNullOrWhiteSpace(currency))
                return null;

            return new OrderAcceptCost
            {
                Price = Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero) * 100m,
                Currency = currency
            };
        }

        return null;
    }
}
