using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface IHomeAccountLookupRepository
{
    AccountTypeModel GetUserCrmAccountType(string userName);
}

public class HomeAccountLookupRepository : IHomeAccountLookupRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public HomeAccountLookupRepository(ICrmClientFactory crmFactory)
    {
        _crmFactory = crmFactory;
    }

    public AccountTypeModel GetUserCrmAccountType(string userName)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("new_stanowisko"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("middlename", ConditionOperator.Equal, userName)
                }
            }
        };

        var result = service.RetrieveMultiple(query);
        var entity = result.Entities.FirstOrDefault();
        if (entity != null && entity.Contains("new_stanowisko") && entity["new_stanowisko"] is OptionSetValue opt)
        {
            return new AccountTypeModel
            {
                id = opt.Value,
                name = entity.FormattedValues.TryGetValue("new_stanowisko", out var label) ? label : null
            };
        }

        return new AccountTypeModel { id = null, name = null };
    }
}
