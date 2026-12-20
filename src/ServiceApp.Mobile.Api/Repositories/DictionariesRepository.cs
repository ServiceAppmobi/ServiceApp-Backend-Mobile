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
        var query = new QueryExpression("new_kraj")
        {
            ColumnSet = new ColumnSet("new_krajid", "new_name", "new_prefiks", "new_kodkraju")
        };
        query.AddOrder("new_name", OrderType.Ascending);

        return service.RetrieveMultiple(query).Entities.Select(e => new CountryModel
        {
            id = e.Id,
            name = e.GetAttributeValue<string>("new_name"),
            prefix = e.GetAttributeValue<string>("new_prefiks"),
            countryCode = e.GetAttributeValue<string>("new_kodkraju")
        }).ToList();
    }

    public List<ServiceIdModel> GetAllTypesServices(CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var langCode = GetLanguageOptionValue(culture);

        var query = new QueryExpression("new_typyuslug_tlumaczenia")
        {
            ColumnSet = new ColumnSet("new_typuslugi", "new_name"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_jezyk", ConditionOperator.Equal, langCode)
                }
            }
        };
        query.AddOrder("new_name", OrderType.Ascending);

        return service.RetrieveMultiple(query).Entities
            .Where(e => e.Contains("new_typuslugi") && e["new_typuslugi"] is EntityReference)
            .Select(e => new ServiceIdModel
            {
                id = ((EntityReference)e["new_typuslugi"]).Id,
                name = e.GetAttributeValue<string>("new_name")
            }).ToList();
    }

    public List<FailureSubject> GetFailureSubjects(CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var langCode = GetLanguageOptionValue(culture);

        var query = new QueryExpression("new_tematy_tlumaczenia")
        {
            ColumnSet = new ColumnSet("new_temat", "new_name"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_jezyk", ConditionOperator.Equal, langCode)
                }
            }
        };
        query.AddOrder("new_name", OrderType.Ascending);

        return service.RetrieveMultiple(query).Entities
            .Where(e => e.Contains("new_temat") && e["new_temat"] is EntityReference)
            .Select(e => new FailureSubject
            {
                Id = ((EntityReference)e["new_temat"]).Id,
                Name = e.GetAttributeValue<string>("new_name")
            }).ToList();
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
