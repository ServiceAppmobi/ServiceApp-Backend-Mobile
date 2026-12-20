using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface ICommunityRepository
{
    bool CheckIfCommunityMember(Guid contactId);
    object GetContactDetails(Guid contactId);
    List<object> GetCommunityBoardMembers(Guid contactId);
    List<object> GetAnnouncements(Guid contactId);
    List<object> GetFailureReports(Guid contactId);
    BaseOperationResult RegisterFailureReport(Guid contactId, RegisterReport request);
}

public interface IRealEstateRepository
{
    List<object> GetRealEstates(Guid contactId);
}

public class CommunityRepository : ICommunityRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public CommunityRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public bool CheckIfCommunityMember(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("contact", contactId, new ColumnSet("parentcustomerid"));
        return entity.Contains("parentcustomerid") && entity["parentcustomerid"] != null;
    }

    public object GetContactDetails(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("contact", contactId,
            new ColumnSet("contactid", "firstname", "lastname", "emailaddress1", "mobilephone", "parentcustomerid"));
        return new
        {
            id = entity.Id,
            firstName = entity.GetAttributeValue<string>("firstname"),
            lastName = entity.GetAttributeValue<string>("lastname"),
            email = entity.GetAttributeValue<string>("emailaddress1"),
            phone = entity.GetAttributeValue<string>("mobilephone"),
            communityId = entity.GetAttributeValue<EntityReference>("parentcustomerid")?.Id
        };
    }

    public List<object> GetCommunityBoardMembers(Guid contactId) => new();
    public List<object> GetAnnouncements(Guid contactId) => new();

    public List<object> GetFailureReports(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("incident")
        {
            ColumnSet = new ColumnSet("incidentid", "title", "description", "createdon", "statuscode"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("customerid", ConditionOperator.Equal, contactId) }
            }
        };
        query.AddOrder("createdon", OrderType.Descending);

        return service.RetrieveMultiple(query).Entities.Select(e => (object)new
        {
            id = e.Id,
            title = e.GetAttributeValue<string>("title"),
            description = e.GetAttributeValue<string>("description"),
            createdOn = e.GetAttributeValue<DateTime?>("createdon"),
            statusCode = e.GetAttributeValue<OptionSetValue>("statuscode")?.Value
        }).ToList();
    }

    public BaseOperationResult RegisterFailureReport(Guid contactId, RegisterReport request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var incident = new Entity("incident")
        {
            ["customerid"] = new EntityReference("contact", contactId),
            ["title"] = request.Subject ?? "Failure report",
            ["description"] = request.Description ?? string.Empty
        };
        service.Create(incident);
        return new BaseOperationResult(true);
    }
}

public class RealEstateRepository : IRealEstateRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public RealEstateRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<object> GetRealEstates(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_lokale")
        {
            ColumnSet = new ColumnSet("new_lokaleid", "new_name", "new_adres"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_kontakt", ConditionOperator.Equal, contactId) }
            }
        };

        return service.RetrieveMultiple(query).Entities.Select(e => (object)new
        {
            id = e.Id,
            name = e.GetAttributeValue<string>("new_name"),
            address = e.GetAttributeValue<string>("new_adres")
        }).ToList();
    }
}
