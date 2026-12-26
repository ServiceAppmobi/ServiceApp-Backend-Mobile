using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Consts;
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

    private static object Attr(Entity e, string name)
    {
        if (e == null) return null;
        foreach (var pair in e.Attributes)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        return null;
    }

    private static string Text(Entity e, params string[] names)
    {
        foreach (var name in names)
            if (Attr(e, name) is string s && !string.IsNullOrWhiteSpace(s)) return s;
        return null;
    }

    private static bool BoolAttr(Entity e, string name)
        => Attr(e, name) is bool b && b;

    private static DateTime CreatedOn(Entity e)
        => Attr(e, "createdon") is DateTime dt ? dt : DateTime.MinValue;

    private static DateTime? DateAttr(Entity e, params string[] names)
    {
        foreach (var name in names)
            if (Attr(e, name) is DateTime dt) return dt;
        return null;
    }

    private static string FormattedAttr(Entity e, string name)
    {
        if (e?.FormattedValues == null) return null;
        foreach (var pair in e.FormattedValues)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        return null;
    }

    private static string ResolveLookupName(IOrganizationService service, EntityReference reference)
    {
        if (reference == null) return null;
        try
        {
            var target = service.Retrieve(reference.LogicalName, reference.Id, new ColumnSet(true));
            return Text(target, "new_name", "name") ?? reference.Name;
        }
        catch
        {
            return reference.Name;
        }
    }

    public object GetContactDetails(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var communityRef = GetCommunityAccountReference(service, contactId);
        if (communityRef == null) return null;

        var account = service.Retrieve("account", communityRef.Id, new ColumnSet(true));

        string accountant = null;
        string accountantPhone = null;
        var accountantQuery = new QueryExpression("new_ksiegowy")
        {
            ColumnSet = new ColumnSet(true),
            TopCount = 1,
            Criteria = new FilterExpression(LogicalOperator.Or)
        };
        for (var i = 1; i <= 5; i++)
            accountantQuery.Criteria.AddCondition($"new_wspolnota{i}", ConditionOperator.Equal, communityRef.Id);
        var accountantEntity = service.RetrieveMultiple(accountantQuery).Entities.FirstOrDefault();
        if (accountantEntity != null)
        {
            var first = Text(accountantEntity, "new_imie", "firstname");
            var last = Text(accountantEntity, "new_name", "lastname");
            accountant = $"{first} {last}".Trim();
            if (string.IsNullOrEmpty(accountant)) accountant = null;
            accountantPhone = Text(accountantEntity, "new_telefonkomorkowy", "telephone1", "mobilephone");
        }

        var postalRef = Attr(account, "new_kodpocztowy") as EntityReference;
        var primaryContactRef = Attr(account, "primarycontactid") as EntityReference;
        var skypeValue = Attr(account, "new_numerSkype") ?? Attr(account, "new_numerskype");
        var skype = skypeValue is string skypeText ? skypeText : ResolveLookupName(service, skypeValue as EntityReference);

        return new
        {
            name = Text(account, "name"),
            address = Text(account, "address1_line1"),
            nr = ResolveLookupName(service, Attr(account, "new_numerbudynku") as EntityReference),
            city = Text(account, "address1_city"),
            postalCode = ResolveLookupName(service, postalRef),
            postalCodeId = postalRef?.Id.ToString(),
            region = Text(account, "address1_stateorprovince"),
            country = Text(account, "address1_country"),
            countryid = (Attr(account, "address1_addressid") as EntityReference)?.Id.ToString(),
            phone = Text(account, "new_telefonkomrkowy", "telephone1"),
            email = Text(account, "emailaddress1"),
            contact = ResolveLookupName(service, primaryContactRef),
            skype,
            accountant,
            phoneNr = accountantPhone
        };
    }

    public List<object> GetCommunityBoardMembers(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var communityRef = GetCommunityAccountReference(service, contactId);
        if (communityRef == null) return new List<object>();

        var account = service.Retrieve("account", communityRef.Id, new ColumnSet(true));
        var showSurname = BoolAttr(account, "new_udostpninazwiska");
        var showEmail = BoolAttr(account, "new_udostpniemail");
        var showPhone = BoolAttr(account, "new_udostpnitelefon");

        var memberIds = new List<Guid>();
        // Dataverse schema names from the generated CRM model (crm.cs) -
        // they are not a regular roman-numeral pattern.
        var memberAttributes = new[]
        {
            "new_iczlonekzarzadu", "new_iiczonekzarzdu", "new_iiiczonekzarzdu",
            "new_ivczonekzarzdu", "new_vczonekzarzdu", "new_viczonekzarzdu",
            "new_viiczonekzarzdu", "new_viiiiczonekzarzdu", "new_ixczonekzarzdu"
        };
        foreach (var attr in memberAttributes)
        {
            if (Attr(account, attr) is EntityReference memberRef && !memberIds.Contains(memberRef.Id))
                memberIds.Add(memberRef.Id);
        }
        if (memberIds.Count == 0) return new List<object>();

        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid", "firstname", "lastname", "mobilephone", "emailaddress1"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("contactid", ConditionOperator.In, memberIds.Cast<object>().ToArray()) }
            }
        };

        return service.RetrieveMultiple(query).Entities
            .OrderBy(x => Text(x, "firstname"))
            .Select(x => (object)new
            {
                fullName = $"{Text(x, "firstname")}{(showSurname ? " " + Text(x, "lastname") : string.Empty)}".Trim(),
                phone = showPhone ? Text(x, "mobilephone") : null,
                email = showEmail ? Text(x, "emailaddress1") : null,
                position = (string)null
            })
            .ToList();
    }

    public List<object> GetAnnouncements(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var communityRef = GetCommunityAccountReference(service, contactId);
        if (communityRef == null) return new List<object>();

        var communityName = ResolveLookupName(service, communityRef) ?? communityRef.Name;

        var query = new QueryExpression("new_ogloszenia")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_klient", ConditionOperator.Equal, communityRef.Id) }
            }
        };
        query.AddOrder("createdon", OrderType.Descending);

        var announcements = service.RetrieveMultiple(query).Entities;
        var result = new List<object>();
        var number = 0;
        foreach (var e in announcements)
        {
            number++;
            result.Add(new
            {
                number,
                name = Text(e, "new_name", "name"),
                createDate = DateAttr(e, "createdon"),
                validUntil = DateAttr(e, "new_obowiazujedo", "new_obowiazuje_do"),
                community = communityName,
                messageBody = Text(e, "new_treogloszenia2", "new_tresc", "description")
            });
        }
        return result;
    }

    public List<object> GetFailureReports(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("incident")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression(LogicalOperator.Or)
        };
        query.Criteria.AddCondition("new_kontakt", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("customerid", ConditionOperator.Equal, contactId);
        query.AddOrder("createdon", OrderType.Descending);

        return service.RetrieveMultiple(query).Entities.Select(e => (object)new
        {
            id = e.Id.ToString(),
            title = Text(e, "title"),
            description = Text(e, "description"),
            statusCode = FormattedAttr(e, "statuscode")
                ?? (Attr(e, "statuscode") is OptionSetValue status ? status.Value.ToString() : null),
            priority = FormattedAttr(e, "prioritycode"),
            ticket = Text(e, "ticketnumber"),
            createDate = CreatedOn(e)
        }).ToList();
    }

    public BaseOperationResult RegisterFailureReport(Guid contactId, RegisterReport request)
    {
        var service = _crmFactory.CreateOrganizationService();
        var communityRef = GetCommunityAccountReference(service, contactId);
        if (communityRef == null)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E298 });

        var incident = new Entity("incident")
        {
            ["title"] = request.Title ?? request.Subject ?? "Failure report",
            ["description"] = request.Description ?? string.Empty,
            ["new_kontakt"] = new EntityReference("contact", contactId),
            ["customerid"] = new EntityReference("account", communityRef.Id)
        };
        if (request.SubjectId.HasValue && request.SubjectId.Value != Guid.Empty)
            incident["subjectid"] = new EntityReference("subject", request.SubjectId.Value);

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
