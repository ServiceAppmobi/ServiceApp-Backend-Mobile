using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface IDictionariesRepository
{
    List<CountryModel> GetCountries();
    List<ServiceIdModel> GetAllTypesServices(CultureInfo culture);
    List<FailureSubject> GetFailureSubjects(CultureInfo culture);
    List<DistanceAreaModel> GetDistanceArea();
    List<AccountTypeModel> GetAccountTypes();
    List<CreditCardType> GetCreditCardTypes();
    OptionSetMetadata RetrieveOptionSet(string entityName, string attributeName);
}

public class DictionariesRepository : IDictionariesRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public DictionariesRepository(ICrmClientFactory crmFactory)
    {
        _crmFactory = crmFactory;
    }

    public OptionSetMetadata RetrieveOptionSet(string entityName, string attributeName)
    {
        var service = _crmFactory.CreateOrganizationService();
        var request = new RetrieveAttributeRequest
        {
            EntityLogicalName = entityName,
            LogicalName = attributeName,
            RetrieveAsIfPublished = true
        };
        var response = (RetrieveAttributeResponse)service.Execute(request);
        var metadata = (EnumAttributeMetadata)response.AttributeMetadata;
        return metadata.OptionSet;
    }

    public List<CountryModel> GetCountries()
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_panstwo")
        {
            ColumnSet = new ColumnSet("new_panstwoid", "new_name", "new_kodpanstwa", "new_prefix", "new_aireceptionist"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_udostepnij", ConditionOperator.Equal, true) }
            }
        };
        query.AddOrder("new_name", OrderType.Ascending);

        return service.RetrieveMultiple(query).Entities.Select(e => new CountryModel
        {
            id = e.Id,
            serviceId = e.Id,
            name = e.GetAttributeValue<string>("new_name"),
            countryCode = e.GetAttributeValue<string>("new_kodpanstwa"),
            areaCode = e.GetAttributeValue<EntityReference>("new_prefix")?.Name ?? string.Empty,
            aiReceptionist = e.GetAttributeValue<bool?>("new_aireceptionist") == true
        }).ToList();
    }

    public List<ServiceIdModel> GetAllTypesServices(CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var langCode = GetLanguageOptionValue(culture);
        var rootId = new Guid("E43D2DF3-DA6D-E511-80EA-3863BB35AF60");

        var allSubjects = service.RetrieveMultiple(new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title", "parentsubject")
        }).Entities;

        var groupIds = allSubjects
            .Where(e => e.GetAttributeValue<EntityReference>("parentsubject")?.Id == rootId)
            .Select(e => e.Id)
            .ToHashSet();

        if (groupIds.Count == 0) return new List<ServiceIdModel>();

        var translations = GetSubjectTranslations(service, langCode);

        return allSubjects
            .Where(e =>
            {
                var parent = e.GetAttributeValue<EntityReference>("parentsubject")?.Id;
                return parent.HasValue && groupIds.Contains(parent.Value);
            })
            .Select(e => new ServiceIdModel
            {
                id = e.Id,
                serviceId = e.Id,
                name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
            })
            .OrderBy(x => x.name)
            .ToList();
    }

    public List<FailureSubject> GetFailureSubjects(CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var langCode = GetLanguageOptionValue(culture);
        var rootId = new Guid("785d1889-63ef-e111-8c45-984be17c9a93");

        var translations = GetSubjectTranslations(service, langCode);
        var subjects = service.RetrieveMultiple(new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("parentsubject", ConditionOperator.Equal, rootId) }
            }
        }).Entities;

        return subjects.Select(e => new FailureSubject
        {
            Id = e.Id,
            Name = translations.TryGetValue(e.Id, out var t) ? t : e.GetAttributeValue<string>("title")
        }).OrderBy(x => x.Name).ToList();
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

    public List<DistanceAreaModel> GetDistanceArea()
    {
        var optionSet = RetrieveOptionSet("account", "new_obszardzialalnosci");
        return optionSet.Options.Select(item => new DistanceAreaModel
        {
            id = item.Value,
            value = item.Label?.LocalizedLabels?.FirstOrDefault()?.Label
        }).ToList();
    }

    public List<AccountTypeModel> GetAccountTypes()
    {
        var optionSet = RetrieveOptionSet("contact", "new_stanowisko");
        return optionSet.Options
            .Where(x => x.Value == 100000009 || x.Value == 100000006)
            .Select(item => new AccountTypeModel
            {
                id = item.Value,
                name = item.Label?.LocalizedLabels?.FirstOrDefault()?.Label
            }).ToList();
    }

    public List<CreditCardType> GetCreditCardTypes()
    {
        var optionSet = RetrieveOptionSet("po_creditcard", "po_type");
        return optionSet.Options
            .Where(x => x.Value.HasValue)
            .Select(x => new CreditCardType
            {
                Id = x.Value!.Value,
                Name = x.Label?.LocalizedLabels?.FirstOrDefault()?.Label
            }).ToList();
    }

    public static int GetLanguageOptionValue(CultureInfo culture)
    {
        var lang = (culture?.Name ?? "en-US").Replace('_', '-').ToLowerInvariant();
        return lang switch
        {
            "pl-pl" => 100000000,
            "en-us" or "en-gb" => 100000001,
            "es-la" => 100000002,
            "es-es" => 100000003,
            "es-ve" => 100000014,
            "fr-fr" or "fr-be" => 100000004,
            "pt-br" => 100000005,
            "pt-pt" => 100000006,
            "ru-ru" => 100000007,
            "tr-tr" => 100000008,
            "zh-cn" => 100000009,
            "ja-jp" => 100000010,
            _ => 100000001
        };
    }
}
