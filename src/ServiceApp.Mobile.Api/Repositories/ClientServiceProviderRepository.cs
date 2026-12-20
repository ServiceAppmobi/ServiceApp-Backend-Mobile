using System.Globalization;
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
    List<ServiceProviderSummaryModel> GetServiceProviders(GetCompaniesModel request);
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
            ColumnSet = new ColumnSet("new_zlecenieuslugiid", "new_name", "new_opis", "new_adres", "createdon", "new_datarealizacji", "statuscode", "new_poziomzadowolenia", "new_opinia", "new_oplacone"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_klient", ConditionOperator.Equal, contactId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, statusCode)
                }
            }
        };
        query.AddOrder("createdon", OrderType.Descending);

        return service.RetrieveMultiple(query).Entities.Select(MapOrder).ToList();
    }

    public BaseOperationResult SetDatesAndIssueDescription(Guid contactId, OrderRealizationDateRequest request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", request.OrderId);
        if (request.RealizationDate.HasValue) entity["new_datarealizacji"] = request.RealizationDate.Value;
        if (request.Description != null) entity["new_opis"] = request.Description;
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult SetOrderOpinion(Guid contactId, OrderOpinionRequest request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_zlecenieuslugi", request.OrderId)
        {
            ["new_opinia"] = request.Opinion ?? string.Empty
        };
        var crmRating = ToCrmRating(request.Rating);
        if (crmRating != null) entity["new_poziomzadowolenia"] = crmRating;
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

    internal static OrderSummaryModel MapOrder(Entity e) => new()
    {
        OrderId = e.Id,
        Subject = e.GetAttributeValue<string>("new_name"),
        Description = e.GetAttributeValue<string>("new_opis"),
        Address = e.GetAttributeValue<string>("new_adres"),
        CreatedOn = e.GetAttributeValue<DateTime?>("createdon"),
        RealizationDate = e.GetAttributeValue<DateTime?>("new_datarealizacji"),
        StatusCode = e.GetAttributeValue<OptionSetValue>("statuscode")?.Value,
        Rating = FromCrmRating(e.GetAttributeValue<OptionSetValue>("new_poziomzadowolenia")),
        Opinion = e.GetAttributeValue<string>("new_opinia"),
        IsPaid = e.GetAttributeValue<bool?>("new_oplacone") ?? false
    };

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
        return service.RetrieveMultiple(query).Entities.Select(MapProvider).ToList();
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
            Id = e.Id,
            Name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
        }).OrderBy(x => x.Name).ToList();
    }

    public List<ServiceIdModel> GetServices(Guid? groupId, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var langCode = DictionariesRepository.GetLanguageOptionValue(culture);

        var query = new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title")
        };
        if (groupId.HasValue && groupId.Value != Guid.Empty)
        {
            query.Criteria.AddCondition("parentsubject", ConditionOperator.Equal, groupId.Value);
        }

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

    public List<OrderSummaryModel> GetProviderOrders(Guid accountId, int statusCode)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_zlecenieuslugi")
        {
            ColumnSet = new ColumnSet("new_zlecenieuslugiid", "new_name", "new_opis", "new_adres", "createdon", "new_datarealizacji", "statuscode", "new_poziomzadowolenia", "new_opinia", "new_oplacone"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_uslugodawca", ConditionOperator.Equal, accountId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, statusCode)
                }
            }
        };
        query.AddOrder("createdon", OrderType.Descending);
        return service.RetrieveMultiple(query).Entities.Select(ClientOrderRepository.MapOrder).ToList();
    }

    public OrderSummaryModel GetOrderDetails(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("new_zlecenieuslugi", orderId,
            new ColumnSet("new_zlecenieuslugiid", "new_name", "new_opis", "new_adres", "createdon", "new_datarealizacji", "statuscode", "new_poziomzadowolenia", "new_opinia", "new_oplacone"));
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
