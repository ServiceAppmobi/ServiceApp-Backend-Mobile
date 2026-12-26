using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface IClientOrderRepository
{
    List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode, bool? accepted = null, CultureInfo culture = null);
    BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request);
    BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request);
    BaseOperationResult CloseOrder(Guid contactId, Guid orderId);
    BaseOperationResult DeletePendingOrder(Guid contactId, Guid orderId);
}

public interface IServiceRepository
{
    Task<Guid> RegisterServiceRequestAsync(Guid contactId, RegisterServiceModel request, CancellationToken ct = default);
    OrderSummaryModel GetServiceRequest(Guid orderId);
    ServiceProviderSummaryModel GetServiceProvider(Guid providerId);
    List<ProviderOpinionModel> GetServiceProviderOpinions(Guid providerId);
    Task<List<ServiceProviderSummaryModel>> GetServiceProvidersAsync(Guid contactId, GetCompaniesModel request, CancellationToken ct = default);
    List<ServiceGroupModel> GetServicesGroups(CultureInfo culture);
    List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture);
    List<PromotionRecipientModel> GetPromotionRecipients(Guid providerContactId, double radiusKilometers, int? maxRecipients = null);
    bool ProviderOffersService(Guid providerContactId, Guid serviceId);
}

public interface IProviderOrderRepository
{
    List<OrderSummaryModel> GetProviderOrders(Guid accountId, int infoStatusCode, bool? accepted = null, CultureInfo culture = null);
    OrderSummaryModel GetOrderDetails(Guid orderId);
    BaseOperationResult AcceptOrder(Guid accountId, Guid orderId);
    BaseOperationResult RejectOrder(Guid accountId, Guid orderId);
    BaseOperationResult MarkOrderAsPaid(Guid contactId, Guid orderId);
    OrderAcceptCost GetOrderAcceptCost(Guid contactId);
    AcceptanceOrderState GetAcceptanceState(Guid contactId, Guid orderId);
    List<OpenRequestMapPin> GetOpenRequestsMap(Guid providerContactId);
    List<NearbyPartnerMapPin> GetActivePartnersMap(Guid providerContactId, double latitude, double longitude, double radiusMeters);
}

internal static class CrmValueHelpers
{
    public static List<Entity> RetrieveAll(IOrganizationService service, QueryExpression query, int pageSize = 5000)
    {
        var results = new List<Entity>();
        query.PageInfo = new PagingInfo { Count = Math.Clamp(pageSize, 1, 5000), PageNumber = 1 };
        while (true)
        {
            var page = service.RetrieveMultiple(query);
            results.AddRange(page.Entities);
            if (!page.MoreRecords)
                break;
            query.PageInfo.PageNumber++;
            query.PageInfo.PagingCookie = page.PagingCookie;
        }
        return results;
    }

    public static Guid? ResolveProviderAccountId(IOrganizationService service, Guid contactId)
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
        var account = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        if (account != null) return account.Id;
        var contact = service.Retrieve("contact", contactId, new ColumnSet("parentcustomerid"));
        var parent = contact.GetAttributeValue<EntityReference>("parentcustomerid");
        return parent?.LogicalName == "account" ? parent.Id : null;
    }

    public static double? ParseCoordinate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
    }

    public static double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadiusKm = 6371.0088;
        var dLat = (lat2 - lat1) * Math.PI / 180d;
        var dLon = (lon2 - lon1) * Math.PI / 180d;
        var a = Math.Pow(Math.Sin(dLat / 2d), 2d) +
            Math.Cos(lat1 * Math.PI / 180d) * Math.Cos(lat2 * Math.PI / 180d) *
            Math.Pow(Math.Sin(dLon / 2d), 2d);
        return earthRadiusKm * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
    }

    public static double? ParseRadiusKm(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var match = Regex.Match(label, @"([0-9]+(?:[.,][0-9]+)?)");
        if (!match.Success) return null;
        var normalized = match.Groups[1].Value.Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var radius)
            ? radius : null;
    }

    public static Dictionary<Guid, string> GetSubjectTranslations(IOrganizationService service, int langCode)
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

    public static void ApplyOrderServiceNameTranslations(
        IOrganizationService service, List<OrderSummaryModel> orders, CultureInfo culture)
    {
        if (orders == null || orders.Count == 0) return;
        var langCode = DictionariesRepository.GetLanguageOptionValue(culture);
        var translations = GetSubjectTranslations(service, langCode);
        if (translations.Count == 0) return;
        foreach (var order in orders)
        {
            if (Guid.TryParse(order.serviceId, out var serviceId) &&
                translations.TryGetValue(serviceId, out var translated) &&
                !string.IsNullOrWhiteSpace(translated))
                order.serviceName = translated;
        }
    }

    public static int FromCrmRating(OptionSetValue value) => value?.Value switch
    {
        100000005 => 0,
        100000000 => 1,
        100000001 => 2,
        100000002 => 3,
        100000003 => 4,
        100000004 => 5,
        _ => -1
    };

    public static Dictionary<Guid, string> GetSubjectTranslations(IOrganizationService service, int langCode)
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
}

public class ClientOrderRepository : IClientOrderRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public ClientOrderRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<OrderSummaryModel> GetOrdersByStatus(Guid contactId, int statusCode, bool? accepted = null, CultureInfo culture = null)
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
            },
        };
        query.Criteria.AddCondition("new_uslugazleconaprzez", ConditionOperator.Equal, contactId);
        if (accepted == true)
        {
            query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true);
            query.Criteria.AddCondition("new_firmaprzyjmujacazlecenie", ConditionOperator.NotNull);
        }
        else if (accepted == false)
        {
            query.Criteria.AddFilter(new FilterExpression(LogicalOperator.Or)
            {
                Conditions =
                {
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Null),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, false)
                }
            });
            if (statusCode == 1)
            {
                query.Criteria.AddFilter(new FilterExpression(LogicalOperator.Or)
                {
                    Conditions =
                    {
                        new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Null),
                        new ConditionExpression("new_rozpoczeta_platnosc", ConditionOperator.Equal, true)
                    }
                });
            }
        }
        if (statusCode == 100000000)
        {
            query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true);
            query.Criteria.AddCondition("new_firmaprzyjmujacazlecenie", ConditionOperator.NotNull);
            query.Criteria.AddCondition("new_panstwo", ConditionOperator.NotNull);
        }
        query.AddOrder("new_datarozpoczeciazlecenia", OrderType.Descending);

        var orders = CrmValueHelpers.RetrieveAll(service, query).Select(e => MapOrder(service, e)).ToList();
        CrmValueHelpers.ApplyOrderServiceNameTranslations(service, orders, culture);
        return orders;
    }

    private static BaseOperationResult ClientFailure(string code, string message) =>
        new(false, new ErrorMessage { Code = code, Message = message });

    public BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request)
    {
        var start = request.StartDateTime ?? request.RealizationDate;
        var end = request.EndDateTime;
        var issueDescription = request.IssueDescription ?? request.Description;
        if (!start.HasValue)
            return ClientFailure(CommonConsts.E252, "Start date is required.");
        if (end.HasValue && end.Value <= start.Value)
            return ClientFailure(CommonConsts.E202, "End date must be later than start date.");

        var service = _crmFactory.CreateOrganizationService();
        Entity order;
        try { order = service.Retrieve("new_zlecenieuslugi", request.OrderId,
            new ColumnSet("new_uslugazleconaprzez", "new_potwierdzenieprzyjeciazlecenia", "statuscode")); }
        catch { return ClientFailure(CommonConsts.E039, "The service request cannot be updated."); }

        if (order.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId ||
            order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true ||
            order.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1)
            return ClientFailure(CommonConsts.E039, "The service request cannot be updated.");

        service.Update(new Entity("new_zlecenieuslugi", request.OrderId)
        {
            ["new_datarozpoczeciazlecenia"] = start.Value,
            ["new_datazakonczeniazlecenia"] = end
        });

        var issue = service.RetrieveMultiple(new QueryExpression("annotation")
        {
            ColumnSet = new ColumnSet("notetext"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("objectid", ConditionOperator.Equal, request.OrderId),
                    new ConditionExpression("subject", ConditionOperator.Equal, "Opis problemu")
                }
            }
        }).Entities.FirstOrDefault();

        if (issue == null && !string.IsNullOrWhiteSpace(issueDescription))
        {
            service.Create(new Entity("annotation")
            {
                ["objectid"] = new EntityReference("new_zlecenieuslugi", request.OrderId),
                ["subject"] = "Opis problemu",
                ["notetext"] = issueDescription
            });
        }
        else if (issue != null && string.IsNullOrWhiteSpace(issueDescription))
        {
            service.Delete("annotation", issue.Id);
        }
        else if (issue != null)
        {
            service.Update(new Entity("annotation", issue.Id) { ["notetext"] = issueDescription });
        }

        return new BaseOperationResult(true);
    }

    public BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request)
    {
        var service = _crmFactory.CreateOrganizationService();
        Entity order;
        try { order = service.Retrieve("new_zlecenieuslugi", request.OrderId,
            new ColumnSet("statuscode", "new_uslugazleconaprzez", "new_firmaprzyjmujacazlecenie")); }
        catch { return ClientFailure(CommonConsts.E039, "The completed service request was not found."); }

        if (order.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 100000000 ||
            order.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId)
            return ClientFailure(CommonConsts.E039, "Only your completed service requests can be rated.");

        var existing = service.RetrieveMultiple(new QueryExpression("new_opiniaklienta")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_zlecenieuslugi", ConditionOperator.Equal, request.OrderId) }
            }
        }).Entities.FirstOrDefault();
        if (existing != null)
            return ClientFailure(CommonConsts.E253, "An opinion has already been submitted for this request.");

        var crmRating = ToCrmRating(request.Rating);
        if (crmRating == null)
            return ClientFailure(CommonConsts.E502, "Rating must be between 0 and 5.");

        var customer = service.Retrieve("contact", contactId, new ColumnSet("firstname", "lastname"));
        var companyRef = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        var opinion = new Entity("new_opiniaklienta")
        {
            ["new_zlecenieuslugi"] = new EntityReference("new_zlecenieuslugi", request.OrderId),
            ["new_poziomzadowolenia"] = crmRating,
            ["new_firma"] = companyRef,
            ["new_name"] = string.Join(" ", new[]
            {
                customer.GetAttributeValue<string>("firstname"),
                customer.GetAttributeValue<string>("lastname")
            }.Where(x => !string.IsNullOrWhiteSpace(x))),
            ["new_kontakt"] = new EntityReference("contact", contactId)
        };
        var opinionId = service.Create(opinion);

        if (!string.IsNullOrWhiteSpace(request.Opinion))
        {
            service.Create(new Entity("annotation")
            {
                ["objectid"] = new EntityReference("new_opiniaklienta", opinionId),
                ["notetext"] = request.Opinion
            });
        }

        var providerContactId = Guid.Empty;
        if (companyRef != null)
        {
            var provider = service.Retrieve("account", companyRef.Id, new ColumnSet("primarycontactid"));
            providerContactId = provider.GetAttributeValue<EntityReference>("primarycontactid")?.Id ?? Guid.Empty;
        }
        return new BaseOperationResult(true, new ErrorMessage { Message = providerContactId.ToString() });
    }

    public BaseOperationResult CloseOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        Entity order;
        try { order = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_uslugazleconaprzez", "new_potwierdzenieprzyjeciazlecenia",
                "new_firmaprzyjmujacazlecenie", "statuscode")); }
        catch { return ClientFailure(CommonConsts.E039, "The service request cannot be closed."); }

        var status = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (order.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId ||
            order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") != true ||
            order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie") == null ||
            status == 100000000 || status == 100000001)
            return ClientFailure(CommonConsts.E039, "The service request cannot be closed.");

        service.Update(new Entity("new_zlecenieuslugi", orderId) { ["statuscode"] = new OptionSetValue(100000000) });
        var updated = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet("modifiedon"));
        var modifiedOn = updated.GetAttributeValue<DateTime?>("modifiedon");
        if (modifiedOn.HasValue)
            service.Update(new Entity("new_zlecenieuslugi", orderId) { ["new_datazamknieciazlecenia"] = modifiedOn.Value });
        return new BaseOperationResult(true);
    }

    public BaseOperationResult DeletePendingOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        Entity order;
        try { order = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_uslugazleconaprzez", "new_potwierdzenieprzyjeciazlecenia", "statuscode")); }
        catch { return ClientFailure(CommonConsts.E039, "The pending service request cannot be deleted."); }

        var status = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (order.GetAttributeValue<EntityReference>("new_uslugazleconaprzez")?.Id != contactId ||
            order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true ||
            status == 100000000 || status == 100000001)
            return ClientFailure(CommonConsts.E039, "The pending service request cannot be deleted.");

        service.Update(new Entity("new_zlecenieuslugi", orderId) { ["statuscode"] = new OptionSetValue(100000001) });
        var infos = service.RetrieveMultiple(new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet(false),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId) }
            }
        }).Entities;
        foreach (var info in infos)
            service.Update(new Entity("new_z", info.Id) { ["statuscode"] = new OptionSetValue(100000000) });

        return new BaseOperationResult(true);
    }

    internal static OrderSummaryModel MapOrder(Entity e)
    {
        var serviceRef = e.GetAttributeValue<EntityReference>("new_rodzajuslugi") ?? e.GetAttributeValue<EntityReference>("new_typuslugi");
        var providerRef = e.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        var customerRef = e.GetAttributeValue<EntityReference>("new_uslugazleconaprzez");
        var countryRef = e.GetAttributeValue<EntityReference>("new_panstwo");
        var startDt = e.GetAttributeValue<DateTime?>("new_datarozpoczeciazlecenia") ?? e.GetAttributeValue<DateTime?>("new_datarealizacji");
        var endDt = e.GetAttributeValue<DateTime?>("new_datazakonczeniazlecenia");
        var closedDt = e.GetAttributeValue<DateTime?>("new_datazamknieciazlecenia");
        var streetRef = e.GetAttributeValue<EntityReference>("new_ulica");
        var numberRef = e.GetAttributeValue<EntityReference>("new_numerbudynku");
        var cityRef = e.GetAttributeValue<EntityReference>("new_miejscowosc");
        var postalRef = e.GetAttributeValue<EntityReference>("new_kodpocztowy");
        var street = streetRef?.Name;
        var number = e.GetAttributeValue<string>("new_numer") ?? numberRef?.Name;
        var city = cityRef?.Name;
        var postal = postalRef?.Name;
        var fullAddress = e.GetAttributeValue<string>("new_lokalizacjazgps") ?? e.GetAttributeValue<string>("new_adres");
        var latitude = CrmValueHelpers.ParseCoordinate(e.GetAttributeValue<string>("new_latgeo"));
        var longitude = CrmValueHelpers.ParseCoordinate(e.GetAttributeValue<string>("new_lnggeo"));
        var issueDescription = e.GetAttributeValue<string>("new_opis");

        return new OrderSummaryModel
        {
            id = e.Id,
            serviceId = serviceRef?.Id.ToString(),
            serviceName = serviceRef?.Name ?? e.GetAttributeValue<string>("new_name"),
            serviceProvider = providerRef?.Name,
            startDateTime = startDt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            endDateTime = endDt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            closedDateTime = closedDt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            street = street,
            number = number,
            postalCode = postal,
            city = city,
            country = countryRef?.Name,
            countryId = countryRef?.Id.ToString(),
            Subject = e.GetAttributeValue<string>("new_name"),
            Address = !string.IsNullOrWhiteSpace(fullAddress) ? fullAddress : $"{street} {number}, {city}".Trim(' ', ','),
            Description = issueDescription,
            issueDescription = issueDescription,
            lat = latitude,
            lng = longitude,
            paymentStarted = e.GetAttributeValue<bool?>("new_rozpoczeta_platnosc"),
            customerId = customerRef?.Id,
            IsPaid = e.GetAttributeValue<bool?>("new_oplacone") == true,
            CreatedOn = e.GetAttributeValue<DateTime?>("createdon"),
            RealizationDate = startDt,
            StatusCode = e.GetAttributeValue<OptionSetValue>("statuscode")?.Value,
            rating = CrmValueHelpers.FromCrmRating(e.GetAttributeValue<OptionSetValue>("new_zadowoleniezuslugi"))
        };
    }

    internal static OrderSummaryModel MapOrder(IOrganizationService service, Entity e)
    {
        var model = MapOrder(e);
        var annotations = service.RetrieveMultiple(new QueryExpression("annotation")
        {
            ColumnSet = new ColumnSet("subject", "notetext", "documentbody", "filename"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("objectid", ConditionOperator.Equal, e.Id) }
            },
        }).Entities;

        var opinionRecord = service.RetrieveMultiple(new QueryExpression("new_opiniaklienta")
        {
            ColumnSet = new ColumnSet("new_poziomzadowolenia"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_zlecenieuslugi", ConditionOperator.Equal, e.Id) }
            }
        }).Entities.FirstOrDefault();
        if (opinionRecord != null)
        {
            model.rating = CrmValueHelpers.FromCrmRating(
                opinionRecord.GetAttributeValue<OptionSetValue>("new_poziomzadowolenia"));
            var opinionAnnotation = service.RetrieveMultiple(new QueryExpression("annotation")
            {
                ColumnSet = new ColumnSet("notetext"),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions = { new ConditionExpression("objectid", ConditionOperator.Equal, opinionRecord.Id) }
                }
            }).Entities.FirstOrDefault();
            model.opinion = opinionAnnotation?.GetAttributeValue<string>("notetext");
        }

        var issue = annotations.FirstOrDefault(a =>
            string.Equals(a.GetAttributeValue<string>("subject"), "Opis problemu", StringComparison.OrdinalIgnoreCase));
        if (issue != null)
        {
            model.issueDescription = issue.GetAttributeValue<string>("notetext");
            model.Description = model.issueDescription;
        }

        model.photos = annotations
            .Where(a => !string.IsNullOrWhiteSpace(a.GetAttributeValue<string>("documentbody")))
            .Select(a => a.GetAttributeValue<string>("documentbody"))
            .ToList();

        var customerRef = e.GetAttributeValue<EntityReference>("new_uslugazleconaprzez");
        if (customerRef != null)
        {
            var customer = service.Retrieve("contact", customerRef.Id,
                new ColumnSet("firstname", "lastname", "mobilephone"));
            model.name = customer.GetAttributeValue<string>("firstname");
            model.lastname = customer.GetAttributeValue<string>("lastname");
            model.phone = customer.GetAttributeValue<string>("mobilephone");
        }

        return model;
    }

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
    private readonly IHttpClientFactory _httpClientFactory;

    public ServiceRepository(ICrmClientFactory crmFactory, IConfiguration configuration, IHttpClientFactory httpClientFactory)
    {
        _crmFactory = crmFactory;
        _configuration = configuration;
        _httpClientFactory = httpClientFactory;
    }

    public List<PromotionRecipientModel> GetPromotionRecipients(Guid providerContactId, double radiusKilometers, int? maxRecipients = null)
    {
        var radius = Math.Clamp(double.IsFinite(radiusKilometers) ? radiusKilometers : 10d, 0d, 1000d);
        var service = _crmFactory.CreateOrganizationService();
        var provider = service.Retrieve("contact", providerContactId, new ColumnSet("new_latgeo", "new_lnggeo"));
        var providerLat = CrmValueHelpers.ParseCoordinate(provider.GetAttributeValue<string>("new_latgeo"));
        var providerLng = CrmValueHelpers.ParseCoordinate(provider.GetAttributeValue<string>("new_lnggeo"));
        if (!providerLat.HasValue || !providerLng.HasValue ||
            providerLat.Value is < -90 or > 90 || providerLng.Value is < -180 or > 180)
            return new List<PromotionRecipientModel>();

        var contactQuery = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid", "firstname", "lastname", "new_miejscowosc", "new_latgeo", "new_lnggeo", "new_stanowisko"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("contactid", ConditionOperator.NotEqual, providerContactId),
                    new ConditionExpression("new_latgeo", ConditionOperator.NotNull),
                    new ConditionExpression("new_lnggeo", ConditionOperator.NotNull)
                },
                Filters =
                {
                    new FilterExpression(LogicalOperator.Or)
                    {
                        Conditions =
                        {
                            new ConditionExpression("new_stanowisko", ConditionOperator.Equal, (int)AccountType.AppUser),
                            new ConditionExpression("new_stanowisko", ConditionOperator.Null)
                        }
                    }
                }
            },
            PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
        };

        // The legacy implementation evaluates every contact with coordinates.
        // Use Dataverse paging instead of silently truncating the audience at 5,000.
        var contacts = new List<Entity>();
        EntityCollection contactPage;
        do
        {
            contactPage = service.RetrieveMultiple(contactQuery);
            contacts.AddRange(contactPage.Entities);
            if (contactPage.MoreRecords)
            {
                contactQuery.PageInfo.PageNumber++;
                contactQuery.PageInfo.PagingCookie = contactPage.PagingCookie;
            }
        } while (contactPage.MoreRecords);

        var recipients = new List<PromotionRecipientModel>();
        foreach (var contact in contacts)
        {
            var lat = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_latgeo"));
            var lng = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_lnggeo"));
            if (!lat.HasValue || !lng.HasValue || lat.Value is < -90 or > 90 || lng.Value is < -180 or > 180)
                continue;
            var distance = CrmValueHelpers.DistanceKm(providerLat.Value, providerLng.Value, lat.Value, lng.Value);
            if (distance > radius) continue;
            recipients.Add(new PromotionRecipientModel
            {
                id = contact.Id,
                displayName = string.Join(" ", new[]
                {
                    contact.GetAttributeValue<string>("firstname"),
                    contact.GetAttributeValue<string>("lastname")
                }.Where(x => !string.IsNullOrWhiteSpace(x))),
                city = contact.GetAttributeValue<EntityReference>("new_miejscowosc")?.Name ?? string.Empty,
                distanceKilometers = Math.Round(distance, 1, MidpointRounding.AwayFromZero)
            });
        }

        IEnumerable<PromotionRecipientModel> ordered = recipients.OrderBy(x => x.distanceKilometers);
        if (maxRecipients is > 0) ordered = ordered.Take(Math.Min(maxRecipients.Value, 5000));
        return ordered.ToList();
    }

    public bool ProviderOffersService(Guid providerContactId, Guid serviceId)
    {
        if (providerContactId == Guid.Empty || serviceId == Guid.Empty)
            return false;

        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, providerContactId);
        if (!accountId.HasValue)
            return false;

        var query = new QueryExpression("new_swiadczona_usuga")
        {
            ColumnSet = new ColumnSet(false),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_klient", ConditionOperator.Equal, accountId.Value),
                    new ConditionExpression("new_swiadczona_usluga", ConditionOperator.Equal, serviceId)
                }
            }
        };
        return service.RetrieveMultiple(query).Entities.Count > 0;
    }

    public async Task<Guid> RegisterServiceRequestAsync(Guid contactId, RegisterServiceModel request, CancellationToken ct = default)
    {
        var service = _crmFactory.CreateOrganizationService();
        var subject = service.Retrieve("subject", request.ServiceTypeId, new ColumnSet("title"));

        var placeTypeText = request.PlaceType;
        var latitude = request.Latitude;
        var longitude = request.Longitude;
        Guid? countryId = Guid.TryParse(request.countryId, out var parsedCountry) ? parsedCountry : null;
        Guid? cityId = null;
        Guid? streetId = null;
        Guid? postalId = null;
        string number = request.number;

        if (placeTypeText == "100000001")
        {
            var user = service.Retrieve("contact", contactId,
                new ColumnSet("new_latgeo", "new_lnggeo", "new_ulica", "new_miejscowosc", "new_kodpocztowy", "new_budynek", "new_kraj"));
            latitude ??= CrmValueHelpers.ParseCoordinate(user.GetAttributeValue<string>("new_latgeo"));
            longitude ??= CrmValueHelpers.ParseCoordinate(user.GetAttributeValue<string>("new_lnggeo"));
            var savedStreetName = user.GetAttributeValue<EntityReference>("new_ulica")?.Name;
            streetId = CreateNamedLookup(service, "new_ulica", savedStreetName);
            cityId = user.GetAttributeValue<EntityReference>("new_miejscowosc")?.Id;
            postalId = user.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Id;
            countryId ??= user.GetAttributeValue<EntityReference>("new_kraj")?.Id;
            number ??= user.GetAttributeValue<string>("new_budynek");
        }
        else
        {
            cityId = CreateNamedLookup(service, "new_miejscowosc", request.city);
            postalId = CreateNamedLookup(service, "new_kodpocztowy", request.postalCode);
            streetId = CreateNamedLookup(service, "new_ulica", request.street);
        }

        if (!latitude.HasValue || !longitude.HasValue)
        {
            if (placeTypeText == "100000000")
            {
                var point = await GeocodeAddressAsync(service, countryId, request.street, request.number,
                    request.postalCode, request.city, ct);
                latitude = point?.Latitude;
                longitude = point?.Longitude;
            }
        }

        if (!latitude.HasValue || !longitude.HasValue ||
            !double.IsFinite(latitude.Value) || !double.IsFinite(longitude.Value) ||
            latitude.Value is < -90 or > 90 || longitude.Value is < -180 or > 180)
            throw new InvalidOperationException("The service request location could not be resolved.");

        var address = string.Join(", ", new[] {
            string.Join(" ", new[] { request.street, number }.Where(x => !string.IsNullOrWhiteSpace(x))),
            request.postalCode, request.city
        }.Where(x => !string.IsNullOrWhiteSpace(x)));

        var order = new Entity("new_zlecenieuslugi")
        {
            ["new_rodzajuslugi"] = new EntityReference("subject", request.ServiceTypeId),
            ["new_name"] = subject.GetAttributeValue<string>("title") ?? string.Empty,
            ["new_uslugazleconaprzez"] = new EntityReference("contact", contactId),
            ["new_usugaprzyjetaprzez"] = new EntityReference("contact", contactId),
            ["new_potwierdzenieprzyjeciazlecenia"] = false,
            ["new_latgeo"] = latitude.Value.ToString(CultureInfo.InvariantCulture),
            ["new_lnggeo"] = longitude.Value.ToString(CultureInfo.InvariantCulture),
            ["statuscode"] = new OptionSetValue(1)
        };
        if (countryId.HasValue) order["new_panstwo"] = new EntityReference("new_panstwo", countryId.Value);
        if (streetId.HasValue) order["new_ulica"] = new EntityReference("new_ulica", streetId.Value);
        if (cityId.HasValue) order["new_miejscowosc"] = new EntityReference("new_miejscowosc", cityId.Value);
        if (postalId.HasValue) order["new_kodpocztowy"] = new EntityReference("new_kodpocztowy", postalId.Value);
        if (!string.IsNullOrWhiteSpace(number)) order["new_numer"] = number;
        if (!string.IsNullOrWhiteSpace(address)) order["new_lokalizacjazgps"] = address;
        if (int.TryParse(placeTypeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var placeType))
            order["new_typlokalicacji"] = new OptionSetValue(placeType);
        var startDate = request.StartDateTime ?? request.RealizationDate;
        if (startDate.HasValue) order["new_datarozpoczeciazlecenia"] = startDate.Value;
        if (request.EndDateTime.HasValue) order["new_datazakonczeniazlecenia"] = request.EndDateTime.Value;

        var orderId = service.Create(order);
        var description = request.issueDescription ?? request.Description;
        if (!string.IsNullOrWhiteSpace(description))
        {
            service.Create(new Entity("annotation")
            {
                ["objectid"] = new EntityReference("new_zlecenieuslugi", orderId),
                ["subject"] = "Opis problemu",
                ["notetext"] = description
            });
        }

        foreach (var photo in request.photos ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(photo)) continue;
            var base64 = photo.Contains(',') && photo[..photo.IndexOf(',')].Contains("base64", StringComparison.OrdinalIgnoreCase)
                ? photo[(photo.IndexOf(',') + 1)..] : photo;
            try { Convert.FromBase64String(base64); }
            catch (FormatException) { continue; }
            service.Create(new Entity("annotation")
            {
                ["objectid"] = new EntityReference("new_zlecenieuslugi", orderId),
                ["subject"] = "Service request photo",
                ["documentbody"] = base64,
                ["filename"] = $"{Guid.NewGuid():N}.jpg",
                ["mimetype"] = "image/jpeg"
            });
        }

        var providerIds = (request.ProviderIds ?? new List<Guid>())
            .Concat((request.serviceProviders ?? new List<string>())
                .Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty))
            .Where(x => x != Guid.Empty).Distinct();

        foreach (var providerContactId in providerIds)
        {
            var accountQuery = new QueryExpression("account")
            {
                ColumnSet = new ColumnSet("accountid"),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("primarycontactid", ConditionOperator.Equal, providerContactId),
                        new ConditionExpression("businesstypecode", ConditionOperator.Equal, 100000001)
                    }
                }
            };
            var providerAccount = service.RetrieveMultiple(accountQuery).Entities.FirstOrDefault();
            if (providerAccount == null) continue;

            var serviceLinkQuery = new QueryExpression("new_swiadczona_usuga")
            {
                ColumnSet = new ColumnSet(false),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("new_klient", ConditionOperator.Equal, providerAccount.Id),
                        new ConditionExpression("new_swiadczona_usluga", ConditionOperator.Equal, request.ServiceTypeId)
                    }
                }
            };
            if (service.RetrieveMultiple(serviceLinkQuery).Entities.Count == 0) continue;

            service.Create(new Entity("new_z")
            {
                ["new_name"] = "Informacja o zgłoszeniu",
                ["new_osobazglaszajaca"] = new EntityReference("contact", contactId),
                ["new_informacjawysanadofirmid"] = new EntityReference("new_zlecenieuslugi", orderId),
                ["new_potwierdzenieprzyjecia"] = false,
                ["statuscode"] = new OptionSetValue(1),
                ["new_informacjawysanado"] = new EntityReference("account", providerAccount.Id)
            });
        }
        return orderId;
    }

        public OrderSummaryModel GetServiceRequest(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet(true));
        return ClientOrderRepository.MapOrder(service, entity);
    }

    public ServiceProviderSummaryModel GetServiceProvider(Guid providerId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, providerId);
        if (!accountId.HasValue) return null;

        var account = service.Retrieve("account", accountId.Value,
            new ColumnSet("accountid", "name", "description", "primarycontactid", "new_ulica",
                "new_numerbudynku", "new_miejscowo", "new_kodpocztowy", "new_panstwo", "new_obszardzialalnosci"));
        var contact = service.Retrieve("contact", providerId,
            new ColumnSet("new_latgeo", "new_lnggeo", "mobilephone", "emailaddress1", "entityimage"));
        // Provider profile ratings must aggregate orders assigned to this provider account.
        // GetServiceProviderOpinions is the client-facing history endpoint and expects a client contact ID.
        var ratings = ReadProviderRatings(service, accountId.Value);
        var areaValue = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
        string areaLabel = null;
        if (areaValue.HasValue)
        {
            var metadata = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
            {
                EntityLogicalName = "account",
                LogicalName = "new_obszardzialalnosci",
                RetrieveAsIfPublished = true
            });
            areaLabel = ((EnumAttributeMetadata)metadata.AttributeMetadata).OptionSet.Options
                .FirstOrDefault(o => o.Value == areaValue.Value)?.Label?.UserLocalizedLabel?.Label;
        }

        var street = account.GetAttributeValue<EntityReference>("new_ulica")?.Name;
        var number = account.GetAttributeValue<EntityReference>("new_numerbudynku")?.Name;
        var latitude = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_latgeo"));
        var longitude = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_lnggeo"));
        return new ServiceProviderSummaryModel
        {
            Id = providerId,
            Name = account.GetAttributeValue<string>("name"),
            Description = account.GetAttributeValue<string>("description"),
            Phone = contact.GetAttributeValue<string>("mobilephone"),
            Email = contact.GetAttributeValue<string>("emailaddress1"),
            Photo = contact.GetAttributeValue<byte[]>("entityimage") is byte[] imageBytes ? Convert.ToBase64String(imageBytes) : null,
            Address = $"{street} {number}, {account.GetAttributeValue<EntityReference>("new_miejscowo")?.Name}".Trim(' ', ','),
            Street = street,
            StreetNumber = number,
            streetNr = number,
            PostalCode = account.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Name,
            City = account.GetAttributeValue<EntityReference>("new_miejscowo")?.Name,
            Country = account.GetAttributeValue<EntityReference>("new_panstwo")?.Name,
            DistanceArea = areaValue,
            businessArea = areaValue ?? 0,
            businessAreaValue = areaLabel,
            Latitude = latitude,
            Longitude = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_lnggeo")),
            lat = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_latgeo")) ?? 0,
            lng = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_lnggeo")) ?? 0,
            AverageRating = ratings.Count == 0 ? 0 : Math.Round(ratings.Average(), 2),
            rating = ratings.Count == 0 ? 0 : (int)Math.Round(ratings.Average(), MidpointRounding.AwayFromZero),
            RatingsNumber = ratings.Count
        };
    }

    public List<ProviderOpinionModel> GetServiceProviderOpinions(Guid clientContactId)
    {
        if (clientContactId == Guid.Empty)
            return new List<ProviderOpinionModel>();

        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_firmaprzyjmujacazlecenie", "new_zadowoleniezuslugi"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_uslugazleconaprzez", ConditionOperator.Equal, clientContactId),
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.NotNull),
                    new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true),
                    new ConditionExpression("new_zadowoleniezuslugi", ConditionOperator.NotNull)
                }
            },
            Orders = { new OrderExpression("createdon", OrderType.Descending) }
        };

        var results = new List<ProviderOpinionModel>();
        foreach (var order in CrmValueHelpers.RetrieveAll(service, query))
        {
            var provider = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
            if (provider == null)
                continue;

            var providerName = provider.Name;
            if (string.IsNullOrWhiteSpace(providerName))
            {
                try
                {
                    providerName = service.Retrieve("account", provider.Id, new ColumnSet("name"))
                        .GetAttributeValue<string>("name");
                }
                catch
                {
                    providerName = string.Empty;
                }
            }

            var annotation = service.RetrieveMultiple(new QueryExpression("annotation")
            {
                ColumnSet = new ColumnSet("notetext"),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("objectid", ConditionOperator.Equal, order.Id),
                        new ConditionExpression("objecttypecode", ConditionOperator.Equal, "new_zlecenieuslugi")
                    }
                }
            }).Entities.FirstOrDefault();

            results.Add(new ProviderOpinionModel
            {
                name = providerName ?? string.Empty,
                rating = Math.Max(0, CrmValueHelpers.FromCrmRating(order.GetAttributeValue<OptionSetValue>("new_zadowoleniezuslugi"))),
                opinion = annotation?.GetAttributeValue<string>("notetext") ?? string.Empty
            });
        }

        return results;
    }

    private static List<int> ReadProviderRatings(IOrganizationService service, Guid accountId)
    {
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_zadowoleniezuslugi"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Equal, accountId)
                }
            }
        };

        // Legacy GetServiceProviders averages every order assigned to the provider;
        // unrated orders contribute zero to both the average and the count.
        return CrmValueHelpers.RetrieveAll(service, query)
            .Select(order =>
            {
                var value = order.GetAttributeValue<OptionSetValue>("new_zadowoleniezuslugi");
                return value == null ? 0 : Math.Max(0, CrmValueHelpers.FromCrmRating(value));
            })
            .ToList();
    }


    public async Task<List<ServiceProviderSummaryModel>> GetServiceProvidersAsync(Guid contactId, GetCompaniesModel request, CancellationToken ct = default)
    {
        var serviceTypeId = request?.ServiceTypeId;
        if (!serviceTypeId.HasValue && Guid.TryParse(request?.serviceId, out var parsedServiceId))
            serviceTypeId = parsedServiceId;
        if (!serviceTypeId.HasValue || serviceTypeId.Value == Guid.Empty)
            return new List<ServiceProviderSummaryModel>();

        var service = _crmFactory.CreateOrganizationService();
        var userLatitude = request.Latitude ?? CrmValueHelpers.ParseCoordinate(request.lat);
        var userLongitude = request.Longitude ?? CrmValueHelpers.ParseCoordinate(request.lng);
        if ((!userLatitude.HasValue || !userLongitude.HasValue) && request.placeType == "100000000")
        {
            var point = await GeocodeAddressAsync(service,
                Guid.TryParse(request.countryId, out var countryId) ? countryId : null,
                request.street, request.number, request.postalCode, request.city, ct);
            if (point == null)
                throw new InvalidOperationException("The supplied service address could not be geocoded.");
            userLatitude = point.Value.Latitude;
            userLongitude = point.Value.Longitude;
        }
        else if ((!userLatitude.HasValue || !userLongitude.HasValue) && request.placeType == "100000002")
        {
            throw new InvalidOperationException("GPS coordinates are missing.");
        }
        else if (!userLatitude.HasValue || !userLongitude.HasValue)
        {
            var user = service.Retrieve("contact", contactId, new ColumnSet("new_latgeo", "new_lnggeo"));
            userLatitude = CrmValueHelpers.ParseCoordinate(user.GetAttributeValue<string>("new_latgeo"));
            userLongitude = CrmValueHelpers.ParseCoordinate(user.GetAttributeValue<string>("new_lnggeo"));
        }
        if (!userLatitude.HasValue || !userLongitude.HasValue ||
            !double.IsFinite(userLatitude.Value) || !double.IsFinite(userLongitude.Value) ||
            userLatitude.Value is < -90 or > 90 || userLongitude.Value is < -180 or > 180)
            return new List<ServiceProviderSummaryModel>();

        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet(
                "accountid", "name", "description", "primarycontactid",
                "new_ulica", "new_numerbudynku", "new_kodpocztowy", "new_miejscowo",
                "new_panstwo", "new_obszardzialalnosci"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("businesstypecode", ConditionOperator.Equal, 100000001) }
            },
            Distinct = true,
        };
        var serviceLink = query.AddLink("new_swiadczona_usuga", "accountid", "new_klient", JoinOperator.Inner);
        serviceLink.Columns = new ColumnSet(false);
        serviceLink.LinkCriteria.AddCondition("new_swiadczona_usluga", ConditionOperator.Equal, serviceTypeId.Value);

        var accounts = CrmValueHelpers.RetrieveAll(service, query);
        if (accounts.Count == 0) return new List<ServiceProviderSummaryModel>();

        var metadata = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
        {
            EntityLogicalName = "account",
            LogicalName = "new_obszardzialalnosci",
            RetrieveAsIfPublished = true
        });
        var options = ((EnumAttributeMetadata)metadata.AttributeMetadata).OptionSet.Options;
        var radiusByValue = options.Where(o => o.Value.HasValue)
            .Select(o => new
            {
                Value = o.Value.Value,
                Radius = ParseRadiusKm(o.Label?.UserLocalizedLabel?.Label ??
                    o.Label?.LocalizedLabels?.FirstOrDefault()?.Label)
            })
            .Where(o => o.Radius.HasValue)
            .ToDictionary(o => o.Value, o => o.Radius.Value);

        var results = new List<ServiceProviderSummaryModel>();
        foreach (var account in accounts)
        {
            var areaValue = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
            if (!areaValue.HasValue || !radiusByValue.TryGetValue(areaValue.Value, out var providerRadiusKm))
                continue;
            if (request.RadiusKm is double requestedRadius && double.IsFinite(requestedRadius) &&
                requestedRadius > 0 && requestedRadius <= 1000)
                providerRadiusKm = Math.Min(providerRadiusKm, requestedRadius);

            var contactRef = account.GetAttributeValue<EntityReference>("primarycontactid");
            Entity contact;
            if (contactRef != null)
                contact = service.Retrieve("contact", contactRef.Id, new ColumnSet("new_latgeo", "new_lnggeo", "mobilephone", "emailaddress1"));
            else
                contact = service.RetrieveMultiple(new QueryExpression("contact")
                {
                    ColumnSet = new ColumnSet("new_latgeo", "new_lnggeo", "mobilephone", "emailaddress1", "entityimage"),
                    TopCount = 1,
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("parentcustomerid", ConditionOperator.Equal, account.Id),
                            new ConditionExpression("new_stanowisko", ConditionOperator.Equal, 100000006)
                        }
                    }
                }).Entities.FirstOrDefault();
            if (contact == null) continue;

            var providerLatitude = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_latgeo"));
            var providerLongitude = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_lnggeo"));
            if (!providerLatitude.HasValue || !providerLongitude.HasValue) continue;
            var distanceKm = CrmValueHelpers.DistanceKm(userLatitude.Value, userLongitude.Value, providerLatitude.Value, providerLongitude.Value);
            if (distanceKm > providerRadiusKm) continue;

            var ratings = ReadProviderRatings(service, account.Id);

            var street = account.GetAttributeValue<EntityReference>("new_ulica")?.Name;
            var number = account.GetAttributeValue<EntityReference>("new_numerbudynku")?.Name;
            var postal = account.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Name;
            var city = account.GetAttributeValue<EntityReference>("new_miejscowo")?.Name;
            var averageRating = ratings.Count == 0 ? 0 : ratings.Sum() / ratings.Count;
            results.Add(new ServiceProviderSummaryModel
            {
                Id = contact.Id,
                Name = account.GetAttributeValue<string>("name"),
                Description = account.GetAttributeValue<string>("description"),
                Phone = contact.GetAttributeValue<string>("mobilephone"),
                Email = contact.GetAttributeValue<string>("emailaddress1"),
                Photo = contact.GetAttributeValue<byte[]>("entityimage") is byte[] imageBytes ? Convert.ToBase64String(imageBytes) : null,
                Address = $"{street} {number}, {city}".Trim(' ', ','),
                Street = street, StreetNumber = number, streetNr = number,
                PostalCode = postal, City = city,
                Country = account.GetAttributeValue<EntityReference>("new_panstwo")?.Name,
                DistanceArea = areaValue, businessArea = areaValue.Value,
                businessAreaValue = options.FirstOrDefault(o => o.Value == areaValue.Value)?.Label?.UserLocalizedLabel?.Label
                    ?? options.FirstOrDefault(o => o.Value == areaValue.Value)?.Label?.LocalizedLabels?.FirstOrDefault()?.Label,
                Latitude = providerLatitude, Longitude = providerLongitude,
                lat = providerLatitude.Value, lng = providerLongitude.Value,
                AverageRating = averageRating,
                rating = averageRating,
                RatingsNumber = ratings.Count, Distance = (int)Math.Round(distanceKm * 1000, 0)
            });
        }
        return results.OrderBy(x => x.Distance).ToList();
    }

        private static Guid? CreateNamedLookup(IOrganizationService service, string entityName, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var existing = service.RetrieveMultiple(new QueryExpression(entityName)
        {
            ColumnSet = new ColumnSet("new_name"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_name", ConditionOperator.Equal, value.Trim()) }
            }
        }).Entities.FirstOrDefault();
        return existing?.Id ?? service.Create(new Entity(entityName) { ["new_name"] = value.Trim() });
    }

    private async Task<(double Latitude, double Longitude)?> GeocodeAddressAsync(
        IOrganizationService service, Guid? countryId, string street, string number,
        string postalCode, string city, CancellationToken ct)
    {
        var apiKey = _configuration["AppSettings:GoogleAPIkey"] ?? _configuration["GoogleAPIkey"];
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            return null;
        var countryName = countryId.HasValue
            ? service.Retrieve("new_panstwo", countryId.Value, new ColumnSet("new_name")).GetAttributeValue<string>("new_name")
            : null;
        var address = string.Join(", ", new[]
        {
            string.Join(" ", new[] { street, number }.Where(x => !string.IsNullOrWhiteSpace(x))),
            postalCode, city, countryName
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (string.IsNullOrWhiteSpace(address)) return null;

        var url = "https://maps.googleapis.com/maps/api/geocode/json?address=" +
            Uri.EscapeDataString(address) + "&key=" + Uri.EscapeDataString(apiKey);
        using var response = await _httpClientFactory.CreateClient().GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) return null;
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = document.RootElement;
        if (!root.TryGetProperty("status", out var status) || status.GetString() != "OK" ||
            !root.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            return null;
        var location = results[0].GetProperty("geometry").GetProperty("location");
        var lat = location.GetProperty("lat").GetDouble();
        var lng = location.GetProperty("lng").GetDouble();
        if (!double.IsFinite(lat) || !double.IsFinite(lng) || lat is < -90 or > 90 || lng is < -180 or > 180)
            return null;
        return (lat, lng);
    }

    private static double? ParseRadiusKm(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var normalized = label.Replace("km", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim().Replace(',', '.');
        if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var direct))
            return direct;

        var match = Regex.Match(label, @"([0-9]+(?:[.,][0-9]+)?)", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var value = match.Groups[1].Value.Replace(',', '.');
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var radius)
            ? radius : null;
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

        var translations = CrmValueHelpers.GetSubjectTranslations(service, langCode);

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
        var translations = CrmValueHelpers.GetSubjectTranslations(service, langCode);

        return subjects.Select(e => new ServiceIdModel
        {
            id = e.Id,
            serviceId = e.Id,
            name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
        }).OrderBy(x => x.name).ToList();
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

    private static BaseOperationResult Failure(string code, string message) =>
        new(false, new ErrorMessage { Code = code, Message = message });

    public List<NearbyPartnerMapPin> GetActivePartnersMap(
        Guid providerContactId, double latitude, double longitude, double radiusMeters)
    {
        if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
            Math.Abs(latitude) > 90 || Math.Abs(longitude) > 180 ||
            !double.IsFinite(radiusMeters) || radiusMeters < 50 || radiusMeters > 20000)
            return new List<NearbyPartnerMapPin>();

        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid", "firstname", "lastname", "fullname", "new_latgeo", "new_lnggeo"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("statecode", ConditionOperator.Equal, 0),
                    new ConditionExpression("new_stanowisko", ConditionOperator.Equal, (int)AccountType.ServiceProvider),
                    new ConditionExpression("new_latgeo", ConditionOperator.NotNull),
                    new ConditionExpression("new_lnggeo", ConditionOperator.NotNull)
                }
            },
            PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
        };

        var radiusKm = radiusMeters / 1000d;
        var partners = new List<NearbyPartnerMapPin>();
        EntityCollection page;
        do
        {
            page = service.RetrieveMultiple(query);
            foreach (var contact in page.Entities)
            {
                if (contact.Id == providerContactId)
                    continue;

                var lat = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_latgeo"));
                var lng = CrmValueHelpers.ParseCoordinate(contact.GetAttributeValue<string>("new_lnggeo"));
                if (!lat.HasValue || !lng.HasValue ||
                    Math.Abs(lat.Value) > 90 || Math.Abs(lng.Value) > 180 ||
                    (Math.Abs(lat.Value) < 0.0001 && Math.Abs(lng.Value) < 0.0001))
                    continue;

                var distance = CrmValueHelpers.DistanceKm(latitude, longitude, lat.Value, lng.Value);
                if (distance > radiusKm)
                    continue;

                var name = contact.GetAttributeValue<string>("fullname");
                if (string.IsNullOrWhiteSpace(name))
                    name = string.Join(" ", new[]
                    {
                        contact.GetAttributeValue<string>("firstname"),
                        contact.GetAttributeValue<string>("lastname")
                    }.Where(x => !string.IsNullOrWhiteSpace(x)));
                partners.Add(new NearbyPartnerMapPin
                {
                    id = contact.Id,
                    name = string.IsNullOrWhiteSpace(name) ? "Service provider" : name,
                    // Geofence pins use 3-decimal precision to avoid disclosing exact home/business coordinates.
                    lat = Math.Round(lat.Value, 3),
                    lng = Math.Round(lng.Value, 3)
                });
            }

            if (page.MoreRecords)
            {
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
        } while (page.MoreRecords);

        return partners
            .OrderBy(x => CrmValueHelpers.DistanceKm(latitude, longitude, x.lat, x.lng))
            .Take(1000)
            .ToList();
    }

    public List<OpenRequestMapPin> GetOpenRequestsMap(Guid providerContactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, providerContactId);
        if (!accountId.HasValue)
            return new List<OpenRequestMapPin>();

        var provider = service.Retrieve("contact", providerContactId, new ColumnSet("new_latgeo", "new_lnggeo"));
        var providerLat = CrmValueHelpers.ParseCoordinate(provider.GetAttributeValue<string>("new_latgeo"));
        var providerLng = CrmValueHelpers.ParseCoordinate(provider.GetAttributeValue<string>("new_lnggeo"));
        if (!providerLat.HasValue || !providerLng.HasValue)
            return new List<OpenRequestMapPin>();

        var account = service.Retrieve("account", accountId.Value, new ColumnSet("new_obszardzialalnosci"));
        var areaValue = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
        if (!areaValue.HasValue)
            return new List<OpenRequestMapPin>();

        var metadata = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
        {
            EntityLogicalName = "account",
            LogicalName = "new_obszardzialalnosci",
            RetrieveAsIfPublished = true
        });
        var areaOption = ((EnumAttributeMetadata)metadata.AttributeMetadata).OptionSet.Options
            .FirstOrDefault(x => x.Value == areaValue.Value);
        var areaLabel = areaOption?.Label?.UserLocalizedLabel?.Label ??
            areaOption?.Label?.LocalizedLabels?.FirstOrDefault()?.Label;
        var radiusKm = CrmValueHelpers.ParseRadiusKm(areaLabel);
        if (!radiusKm.HasValue || radiusKm.Value <= 0)
            return new List<OpenRequestMapPin>();

        var serviceQuery = new QueryExpression("new_swiadczona_usuga")
        {
            ColumnSet = new ColumnSet("new_swiadczona_usluga"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_klient", ConditionOperator.Equal, accountId.Value) }
            },
            PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
        };
        var serviceIds = new HashSet<Guid>();
        EntityCollection servicePage;
        do
        {
            servicePage = service.RetrieveMultiple(serviceQuery);
            foreach (var link in servicePage.Entities)
            {
                var serviceRef = link.GetAttributeValue<EntityReference>("new_swiadczona_usluga");
                if (serviceRef != null) serviceIds.Add(serviceRef.Id);
            }
            if (servicePage.MoreRecords)
            {
                serviceQuery.PageInfo.PageNumber++;
                serviceQuery.PageInfo.PagingCookie = servicePage.PagingCookie;
            }
        } while (servicePage.MoreRecords);

        if (serviceIds.Count == 0)
            return new List<OpenRequestMapPin>();

        var orderQuery = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet(
                "new_rodzajuslugi", "new_typuslugi", "new_miejscowosc",
                "new_latgeo", "new_lnggeo", "new_firmaprzyjmujacazlecenie",
                "new_potwierdzenieprzyjeciazlecenia", "statuscode"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("statuscode", ConditionOperator.Equal, 1),
                    new ConditionExpression("new_firmaprzyjmujacazlecenie", ConditionOperator.Null),
                    new ConditionExpression("new_latgeo", ConditionOperator.NotNull),
                    new ConditionExpression("new_lnggeo", ConditionOperator.NotNull)
                },
                Filters =
                {
                    new FilterExpression(LogicalOperator.Or)
                    {
                        Conditions =
                        {
                            new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Null),
                            new ConditionExpression("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, false)
                        }
                    }
                }
            },
            PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
        };

        var pins = new List<OpenRequestMapPin>();
        EntityCollection orderPage;
        do
        {
            orderPage = service.RetrieveMultiple(orderQuery);
            foreach (var order in orderPage.Entities)
            {
                var serviceRef = order.GetAttributeValue<EntityReference>("new_rodzajuslugi")
                    ?? order.GetAttributeValue<EntityReference>("new_typuslugi");
                if (serviceRef == null || !serviceIds.Contains(serviceRef.Id))
                    continue;

                var lat = CrmValueHelpers.ParseCoordinate(order.GetAttributeValue<string>("new_latgeo"));
                var lng = CrmValueHelpers.ParseCoordinate(order.GetAttributeValue<string>("new_lnggeo"));
                if (!lat.HasValue || !lng.HasValue)
                    continue;

                var distance = CrmValueHelpers.DistanceKm(providerLat.Value, providerLng.Value, lat.Value, lng.Value);
                if (distance > radiusKm.Value)
                    continue;

                var city = order.GetAttributeValue<EntityReference>("new_miejscowosc")?.Name;
                pins.Add(new OpenRequestMapPin
                {
                    id = order.Id,
                    serviceType = serviceRef.Name ?? "Service request",
                    city = city ?? string.Empty,
                    // Round to roughly kilometre precision; exact customer coordinates
                    // remain hidden until the provider's acceptance payment completes.
                    lat = Math.Round(lat.Value, 2),
                    lng = Math.Round(lng.Value, 2),
                    distanceKm = Math.Round(distance, 1)
                });
            }

            if (orderPage.MoreRecords)
            {
                orderQuery.PageInfo.PageNumber++;
                orderQuery.PageInfo.PagingCookie = orderPage.PagingCookie;
            }
        } while (orderPage.MoreRecords);

        return pins.OrderBy(x => x.distanceKm).ToList();
    }

    public AcceptanceOrderState GetAcceptanceState(Guid contactId, Guid orderId)
    {
        var state = new AcceptanceOrderState();
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return state;

        state.AccountId = accountId.Value;
        Entity order;
        try
        {
            order = service.Retrieve("new_zlecenieuslugi", orderId,
                new ColumnSet("new_panstwo", "new_firmaprzyjmujacazlecenie",
                    "new_potwierdzenieprzyjeciazlecenia", "statuscode"));
        }
        catch
        {
            return state;
        }

        if (order == null || order.Id == Guid.Empty)
            return state;

        state.Found = true;
        var country = order.GetAttributeValue<EntityReference>("new_panstwo");
        state.CountryName = country?.Name;

        var offerQuery = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_potwierdzenieprzyjecia", "statuscode"),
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
        var offer = service.RetrieveMultiple(offerQuery).Entities.FirstOrDefault();
        var assignedToProvider = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie")?.Id == accountId.Value;
        state.BelongsToProvider = offer != null || assignedToProvider;
        state.AlreadyAccepted = assignedToProvider &&
            (order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true ||
             offer?.GetAttributeValue<bool?>("new_potwierdzenieprzyjecia") == true);
        state.IsInactive = !state.AlreadyAccepted &&
            offer?.GetAttributeValue<OptionSetValue>("statuscode")?.Value == 100000000;

        var orderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        state.IsUnavailable = !state.AlreadyAccepted &&
            (orderStatus == 100000000 || orderStatus == 100000001 || orderStatus == 100000002);

        var contact = service.Retrieve("contact", contactId,
            new ColumnSet("new_oplatazaprzyjeciezlecenia"));
        var contactPaymentRequired = contact.GetAttributeValue<bool?>("new_oplatazaprzyjeciezlecenia") == true;
        if (contactPaymentRequired && country != null)
        {
            try
            {
                var countryEntity = service.Retrieve("new_panstwo", country.Id, new ColumnSet("new_servicefee"));
                state.PaymentRequired = countryEntity.GetAttributeValue<bool?>("new_servicefee") == true;
            }
            catch
            {
                state.PaymentRequired = false;
            }
        }

        return state;
    }

    public List<OrderSummaryModel> GetProviderOrders(Guid contactId, int statusCode, bool? accepted = null, CultureInfo culture = null)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return new List<OrderSummaryModel>();

        var providerContact = service.Retrieve("contact", contactId,
            new ColumnSet("new_latgeo", "new_lnggeo", "new_oplatazaprzyjeciezlecenia"));
        var contactPaymentRequired = providerContact.GetAttributeValue<bool?>("new_oplatazaprzyjeciezlecenia") == true;

        if (statusCode == 1 && accepted == false)
        {
            // Legacy pending requests are not plain unassigned orders. Each
            // provider-targeted offer is represented by an active new_z record.
            var infoQuery = new QueryExpression("new_z")
            {
                ColumnSet = new ColumnSet("new_informacjawysanadofirmid", "new_potwierdzenieprzyjecia", "statuscode"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("new_informacjawysanado", ConditionOperator.Equal, accountId.Value),
                        new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.NotNull),
                        new ConditionExpression("new_potwierdzenieprzyjecia", ConditionOperator.NotNull),
                        new ConditionExpression("statuscode", ConditionOperator.Equal, 1)
                    }
                },
            };

            var pending = new List<OrderSummaryModel>();
            foreach (var info in CrmValueHelpers.RetrieveAll(service, infoQuery))
            {
                var orderRef = info.GetAttributeValue<EntityReference>("new_informacjawysanadofirmid");
                if (orderRef == null) continue;

                Entity order;
                try { order = service.Retrieve("new_zlecenieuslugi", orderRef.Id, new ColumnSet(true)); }
                catch { continue; }

                var infoAccepted = info.GetAttributeValue<bool?>("new_potwierdzenieprzyjecia");
                var orderAccepted = order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia");
                var paymentStarted = order.GetAttributeValue<bool?>("new_rozpoczeta_platnosc");
                var stillPending = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value == 1
                    && orderAccepted == false
                    && (infoAccepted == false || (infoAccepted == true && paymentStarted == true));

                if (stillPending)
                {
                    var model = ClientOrderRepository.MapOrder(service, order);
                    EnrichProviderOrder(service, order, model, providerContact, contactPaymentRequired, includePaymentRequirement: true);
                    pending.Add(model);
                }
            }

            var result = pending.OrderByDescending(x => x.RealizationDate ?? DateTime.MinValue).ToList();
            CrmValueHelpers.ApplyOrderServiceNameTranslations(service, result, culture);
            return result;
        }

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
        };

        if (statusCode == 1 || statusCode == 100000000)
            query.Criteria.AddCondition("new_potwierdzenieprzyjeciazlecenia", ConditionOperator.Equal, true);
        if (statusCode == 100000000)
            query.Criteria.AddCondition("new_panstwo", ConditionOperator.NotNull);

        query.AddOrder("new_datarozpoczeciazlecenia", OrderType.Descending);
        var orders = CrmValueHelpers.RetrieveAll(service, query).Select(e =>
        {
            var model = ClientOrderRepository.MapOrder(service, e);
            EnrichProviderOrder(service, e, model, providerContact, contactPaymentRequired, accepted == false);
            return model;
        }).ToList();
        CrmValueHelpers.ApplyOrderServiceNameTranslations(service, orders, culture);
        return orders;
    }

    private static void EnrichProviderOrder(
        IOrganizationService service, Entity order, OrderSummaryModel model,
        Entity providerContact, bool contactPaymentRequired, bool includePaymentRequirement)
    {
        model.distanceToCustomer = GetDistanceString(
            order.GetAttributeValue<string>("new_latgeo"),
            order.GetAttributeValue<string>("new_lnggeo"),
            providerContact.GetAttributeValue<string>("new_latgeo"),
            providerContact.GetAttributeValue<string>("new_lnggeo"));

        if (!includePaymentRequirement) return;

        // Customer contact details and exact address become visible only after
        // the acceptance payment is completed.
        model.customerId = null;
        model.name = null;
        model.lastname = null;
        model.phone = null;
        model.street = null;
        model.number = null;
        model.postalCode = null;
        model.city = null;
        model.country = null;
        model.countryId = null;
        model.Address = null;
        model.lat = null;
        model.lng = null;

        var country = order.GetAttributeValue<EntityReference>("new_panstwo");
        if (!contactPaymentRequired || country == null)
        {
            model.isPaymentRequired = false;
            return;
        }

        var countryEntity = service.Retrieve("new_panstwo", country.Id, new ColumnSet("new_servicefee"));
        model.isPaymentRequired = countryEntity.GetAttributeValue<bool?>("new_servicefee") == true;
    }

    private static string GetDistanceString(string customerLat, string customerLng, string providerLat, string providerLng)
    {
        var cLat = CrmValueHelpers.ParseCoordinate(customerLat);
        var cLng = CrmValueHelpers.ParseCoordinate(customerLng);
        var pLat = CrmValueHelpers.ParseCoordinate(providerLat);
        var pLng = CrmValueHelpers.ParseCoordinate(providerLng);
        if (!cLat.HasValue || !cLng.HasValue || !pLat.HasValue || !pLng.HasValue)
            return string.Empty;

        return $"{CrmValueHelpers.DistanceKm(cLat.Value, cLng.Value, pLat.Value, pLng.Value).ToString("0.#", CultureInfo.InvariantCulture)} km";
    }

    public OrderSummaryModel GetOrderDetails(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId, new ColumnSet(true));
        return ClientOrderRepository.MapOrder(service, entity);
    }

    public BaseOperationResult AcceptOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return Failure(CommonConsts.E258.ToString(), "Provider account was not found.");

        var infoQuery = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_potwierdzenieprzyjecia", "new_osobazglaszajaca", "statuscode"),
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
        var orderInfo = service.RetrieveMultiple(infoQuery).Entities.FirstOrDefault();
        if (orderInfo == null)
            return Failure(CommonConsts.E258.ToString(), "This request is not assigned to this provider.");
        if (orderInfo.GetAttributeValue<OptionSetValue>("statuscode")?.Value == 100000000)
            return Failure(CommonConsts.E259.ToString(), "This provider offer is no longer active.");

        Entity order;
        try
        {
            order = service.Retrieve("new_zlecenieuslugi", orderId,
                new ColumnSet("statuscode", "new_potwierdzenieprzyjeciazlecenia",
                    "new_firmaprzyjmujacazlecenie", "new_rozpoczeta_platnosc", "new_panstwo"));
        }
        catch { return Failure(CommonConsts.E258.ToString(), "The service request was not found."); }

        if (order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true)
            return Failure(CommonConsts.E260.ToString(), "This request has already been paid and accepted.");
        var orderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (orderStatus == 100000000 || orderStatus == 100000001 || orderStatus == 100000002)
            return Failure(CommonConsts.E258.ToString(), "This service request is closed, deleted or rejected.");

        var assignedProvider = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        var paymentStarted = order.GetAttributeValue<bool?>("new_rozpoczeta_platnosc") == true;
        if (paymentStarted && assignedProvider?.Id != accountId.Value)
            return Failure(CommonConsts.E260.ToString(), "Another provider has already started the acceptance payment.");

        service.Update(new Entity("new_z", orderInfo.Id)
        {
            ["new_potwierdzenieprzyjecia"] = true
        });
        service.Update(new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_firmaprzyjmujacazlecenie"] = new EntityReference("account", accountId.Value),
            ["new_rozpoczeta_platnosc"] = true,
            ["new_potwierdzenieprzyjeciazlecenia"] = false
        });

        var providerContact = service.Retrieve("contact", contactId,
            new ColumnSet("new_oplatazaprzyjeciezlecenia"));
        var contactPaymentRequired = providerContact.GetAttributeValue<bool?>("new_oplatazaprzyjeciezlecenia") == true;
        var countryRef = order.GetAttributeValue<EntityReference>("new_panstwo");
        var countryPaymentRequired = countryRef != null &&
            service.Retrieve("new_panstwo", countryRef.Id, new ColumnSet("new_servicefee"))
                .GetAttributeValue<bool?>("new_servicefee") == true;

        if (!contactPaymentRequired || !countryPaymentRequired)
        {
            CompleteProviderAcceptance(service, orderId, accountId.Value);
        }

        var customer = orderInfo.GetAttributeValue<EntityReference>("new_osobazglaszajaca");
        return new BaseOperationResult(true, new ErrorMessage { Message = customer?.Id.ToString() });
    }

        public BaseOperationResult RejectOrder(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return Failure(CommonConsts.E258.ToString(), "Provider account was not found.");

        var infoQuery = new QueryExpression("new_z")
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
        var orderInfo = service.RetrieveMultiple(infoQuery).Entities.FirstOrDefault();
        if (orderInfo == null)
            return Failure(CommonConsts.E258.ToString(), "This request is not assigned to this provider.");
        if (orderInfo.GetAttributeValue<OptionSetValue>("statuscode")?.Value == 100000000)
            return Failure(CommonConsts.E259.ToString(), "This provider offer is no longer active.");

        Entity order;
        try
        {
            order = service.Retrieve("new_zlecenieuslugi", orderId,
                new ColumnSet("statuscode", "new_firmaprzyjmujacazlecenie",
                    "new_rozpoczeta_platnosc", "new_potwierdzenieprzyjeciazlecenia"));
        }
        catch { return Failure(CommonConsts.E258.ToString(), "The service request was not found."); }

        var orderStatus = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (orderStatus == 100000000 || orderStatus == 100000001 || orderStatus == 100000002 ||
            order.GetAttributeValue<bool?>("new_potwierdzenieprzyjeciazlecenia") == true)
            return Failure(CommonConsts.E258.ToString(), "This service request is already accepted or closed.");

        service.Update(new Entity("new_z", orderInfo.Id)
        {
            ["statuscode"] = new OptionSetValue(100000000)
        });

        var activeOffers = service.RetrieveMultiple(new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_zid"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId),
                    new ConditionExpression("statuscode", ConditionOperator.NotNull),
                    new ConditionExpression("statuscode", ConditionOperator.NotEqual, 100000000)
                }
            },
            TopCount = 1
        }).Entities;

        var assignedProvider = order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie");
        if (assignedProvider?.Id == accountId.Value &&
            order.GetAttributeValue<bool?>("new_rozpoczeta_platnosc") == true)
        {
            service.Update(new Entity("new_zlecenieuslugi", orderId)
            {
                ["new_firmaprzyjmujacazlecenie"] = null,
                ["new_rozpoczeta_platnosc"] = false
            });
        }

        if (activeOffers.Count == 0)
            service.Update(new Entity("new_zlecenieuslugi", orderId)
            {
                ["statuscode"] = new OptionSetValue(100000002)
            });

        return new BaseOperationResult(true);
    }

        public BaseOperationResult MarkOrderAsPaid(Guid contactId, Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return Failure(CommonConsts.E258.ToString(), "Provider account was not found.");

        Entity order;
        try
        {
            order = service.Retrieve("new_zlecenieuslugi", orderId,
                new ColumnSet("new_firmaprzyjmujacazlecenie", "new_rozpoczeta_platnosc",
                    "new_potwierdzenieprzyjeciazlecenia", "statuscode"));
        }
        catch { return Failure(CommonConsts.E258.ToString(), "The service request was not found."); }

        if (order.GetAttributeValue<EntityReference>("new_firmaprzyjmujacazlecenie")?.Id != accountId.Value ||
            order.GetAttributeValue<bool?>("new_rozpoczeta_platnosc") != true)
            return Failure(CommonConsts.E258.ToString(), "This provider has not started payment for this order.");

        var status = order.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
        if (status == 100000000 || status == 100000001 || status == 100000002)
            return Failure(CommonConsts.E258.ToString(), "This service request is no longer active.");

        CompleteProviderAcceptance(service, orderId, accountId.Value);
        return new BaseOperationResult(true);
    }

    private static void CompleteProviderAcceptance(IOrganizationService service, Guid orderId, Guid accountId)
    {
        service.Update(new Entity("new_zlecenieuslugi", orderId)
        {
            ["new_firmaprzyjmujacazlecenie"] = new EntityReference("account", accountId),
            ["new_potwierdzenieprzyjeciazlecenia"] = true
        });

        var offers = service.RetrieveMultiple(new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_zid", "new_informacjawysanado"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId) }
            }
        }).Entities;

        foreach (var offer in offers)
        {
            var offerAccount = offer.GetAttributeValue<EntityReference>("new_informacjawysanado");
            if (offerAccount?.Id != accountId)
                service.Update(new Entity("new_z", offer.Id) { ["statuscode"] = new OptionSetValue(100000000) });
        }
    }

        public OrderAcceptCost GetOrderAcceptCost(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return null;

        var account = service.Retrieve("account", accountId.Value, new ColumnSet("new_cennik"));
        var priceList = account.GetAttributeValue<EntityReference>("new_cennik");
        if (priceList == null)
            return null;

        var priceLevelQuery = new QueryExpression("productpricelevel")
        {
            ColumnSet = new ColumnSet("amount", "productid", "transactioncurrencyid"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("pricelevelid", ConditionOperator.Equal, priceList.Id),
                    new ConditionExpression("productid", ConditionOperator.NotNull)
                }
            }
        };
        var priceLevels = CrmValueHelpers.RetrieveAll(service, priceLevelQuery);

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
