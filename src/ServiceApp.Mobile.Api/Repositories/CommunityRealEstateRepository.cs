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
    List<object> GetApartmentsList(Guid contactId);
    List<object> GetRealEstates(Guid contactId);
}

public class CommunityRepository : ICommunityRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public CommunityRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public bool CheckIfCommunityMember(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        return GetCommunityAccountReference(service, contactId) != null;
    }

    public object GetContactDetails(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("contact", contactId,
            new ColumnSet("contactid", "firstname", "lastname", "emailaddress1", "mobilephone"));
        var community = GetCommunityAccountReference(service, contactId);
        return new
        {
            id = entity.Id,
            firstName = entity.GetAttributeValue<string>("firstname"),
            lastName = entity.GetAttributeValue<string>("lastname"),
            email = entity.GetAttributeValue<string>("emailaddress1"),
            phone = entity.GetAttributeValue<string>("mobilephone"),
            communityId = community?.Id
        };
    }

    private static EntityReference GetCommunityAccountReference(IOrganizationService service, Guid contactId)
    {
        var contact = service.Retrieve("contact", contactId, new ColumnSet("parentcustomerid"));
        var parent = contact.GetAttributeValue<EntityReference>("parentcustomerid");
        if (parent != null && string.Equals(parent.LogicalName, "account", StringComparison.OrdinalIgnoreCase))
            return parent;

        // Residents can be linked to a managed community through an apartment
        // even when Contact.ParentCustomerId is empty.
        var query = new QueryExpression("new_lokal")
        {
            // The old generated CRM model exposes this relationship as
            // new_Wsplnota, but the Dataverse logical attribute name differs.
            // Retrieve the matching apartment and discover its account lookup
            // by key rather than issuing a case-sensitive invalid ColumnSet.
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression(LogicalOperator.Or)
        };
        query.Criteria.AddCondition("new_Najemca1", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_wasciciel", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_wlasciciel2", ConditionOperator.Equal, contactId);
        query.AddOrder("new_name", OrderType.Ascending);

        var apartment = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        var community = apartment?.Attributes
            .Where(attribute => attribute.Value is EntityReference
                && (attribute.Key.IndexOf("wspolnota", StringComparison.OrdinalIgnoreCase) >= 0
                    || attribute.Key.IndexOf("wsplnota", StringComparison.OrdinalIgnoreCase) >= 0))
            .Select(attribute => attribute.Value as EntityReference)
            .FirstOrDefault(reference => reference != null
                && string.Equals(reference.LogicalName, "account", StringComparison.OrdinalIgnoreCase));
        return community != null && string.Equals(community.LogicalName, "account", StringComparison.OrdinalIgnoreCase)
            ? community
            : null;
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

    public List<object> GetApartmentsList(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_lokal")
        {
            ColumnSet = new ColumnSet("new_lokalid", "new_name", "new_Najemca1", "new_wasciciel", "new_wlasciciel2"),
            Criteria = new FilterExpression(LogicalOperator.Or)
        };
        query.Criteria.AddCondition("new_Najemca1", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_wasciciel", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_wlasciciel2", ConditionOperator.Equal, contactId);
        query.AddOrder("new_name", OrderType.Ascending);

        return service.RetrieveMultiple(query).Entities.Select(e => (object)new
        {
            id = e.Id.ToString(),
            name = e.GetAttributeValue<string>("new_name"),
            role = e.GetAttributeValue<EntityReference>("new_Najemca1")?.Id == contactId ? "Tenant"
                : e.GetAttributeValue<EntityReference>("new_wasciciel")?.Id == contactId ? "Owner" : "SecondOwner"
        }).ToList();
    }

    public List<object> GetRealEstates(Guid contactId) => GetApartmentsList(contactId);
}
