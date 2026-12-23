using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Repositories;

public interface ICampaignNotificationsRepository
{
    NotificationInboxResponse GetInbox(Guid contactId, int page, int pageSize);
    bool MarkRead(Guid notificationId, Guid contactId);
    NotificationCampaignResult CreateCampaign(CreateNotificationCampaignRequest request);
}

public sealed class CampaignNotificationsRepository : ICampaignNotificationsRepository
{
    private const int ActiveDeviceStatus = 1;
    private readonly ICrmClientFactory _crmFactory;
    private readonly ILogger<CampaignNotificationsRepository> _logger;

    public CampaignNotificationsRepository(ICrmClientFactory crmFactory, ILogger<CampaignNotificationsRepository> logger)
    {
        _crmFactory = crmFactory;
        _logger = logger;
    }

    public NotificationInboxResponse GetInbox(Guid contactId, int page, int pageSize)
    {
        page = Math.Clamp(page, 1, 10000);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_serviceappnotification")
        {
            ColumnSet = new ColumnSet("new_title", "new_message", "new_language", "new_deeplink", "new_createdutc", "new_isread"),
            PageInfo = new PagingInfo { PageNumber = page, Count = pageSize, ReturnTotalRecordCount = false },
            Orders = { new OrderExpression("new_createdutc", OrderType.Descending) },
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("new_contact", ConditionOperator.Equal, contactId);
        var records = service.RetrieveMultiple(query).Entities;
        var items = records.Select(ToInboxItem).ToList();

        var unreadQuery = new QueryExpression("new_serviceappnotification")
        {
            ColumnSet = new ColumnSet(false),
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        unreadQuery.Criteria.AddCondition("new_contact", ConditionOperator.Equal, contactId);
        unreadQuery.Criteria.AddCondition("new_isread", ConditionOperator.Equal, false);
        var unreadCount = service.RetrieveMultiple(unreadQuery).Entities.Count;

        return new NotificationInboxResponse { UnreadCount = unreadCount, Items = items };
    }

    public bool MarkRead(Guid notificationId, Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        Entity record;
        try
        {
            record = service.Retrieve("new_serviceappnotification", notificationId,
                new ColumnSet("new_contact", "new_isread"));
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Notification {NotificationId} was not found", notificationId);
            return false;
        }

        var owner = record.GetAttributeValue<EntityReference>("new_contact");
        if (owner == null || owner.Id != contactId) return false;
        if (record.GetAttributeValue<bool?>("new_isread") == true) return true;

        var update = new Entity("new_serviceappnotification", notificationId)
        {
            ["new_isread"] = true,
            ["new_readutc"] = DateTime.UtcNow
        };
        service.Update(update);
        return true;
    }

    public NotificationCampaignResult CreateCampaign(CreateNotificationCampaignRequest request)
    {
        ValidateCampaign(request);
        var service = _crmFactory.CreateOrganizationService();
        var targets = ResolveTargets(service, request);
        var campaignId = Guid.NewGuid();
        var created = 0;

        foreach (var target in targets)
        {
            var notification = new Entity("new_serviceappnotification")
            {
                ["new_name"] = request.Title.Trim(),
                ["new_title"] = request.Title.Trim(),
                ["new_message"] = request.Message.Trim(),
                ["new_language"] = string.IsNullOrWhiteSpace(request.Language) ? "all" : request.Language.Trim(),
                ["new_deeplink"] = request.DeepLink?.Trim() ?? string.Empty,
                ["new_createdutc"] = DateTime.UtcNow,
                ["new_isread"] = false,
                ["new_contact"] = new EntityReference("contact", target)
            };
            // Campaign ID is stored as a correlation value so CRM reporting can group recipient records.
            notification["new_campaignid"] = campaignId.ToString("D");
            service.Create(notification);
            created++;
        }

        return new NotificationCampaignResult
        {
            CampaignId = campaignId,
            TargetedContacts = targets.Count,
            InboxRecordsCreated = created
        };
    }

    private static List<Guid> ResolveTargets(IOrganizationService service, CreateNotificationCampaignRequest request)
    {
        IEnumerable<Guid> requested;
        if (request.Audience.Equals("contact", StringComparison.OrdinalIgnoreCase))
        {
            requested = new[] { request.ContactId!.Value };
        }
        else if (request.Audience.Equals("contacts", StringComparison.OrdinalIgnoreCase))
        {
            requested = request.ContactIds;
        }
        else
        {
            var devices = new QueryExpression("new_urzadzenia")
            {
                ColumnSet = new ColumnSet("new_kontakt", "new_systemoperacyjny"),
                Criteria = new FilterExpression(LogicalOperator.And)
            };
            devices.Criteria.AddCondition("statuscode", ConditionOperator.Equal, ActiveDeviceStatus);
            var activeDevices = service.RetrieveMultiple(devices).Entities;
            requested = activeDevices
                .Where(d => PlatformMatches(d, request.Platform))
                .Select(d => d.GetAttributeValue<EntityReference>("new_kontakt")?.Id ?? Guid.Empty)
                .Where(id => id != Guid.Empty);
        }

        return requested.Where(id => id != Guid.Empty).Distinct().Take(10000).ToList();
    }

    private static bool PlatformMatches(Entity device, string platform)
    {
        if (string.IsNullOrWhiteSpace(platform) || platform.Equals("all", StringComparison.OrdinalIgnoreCase))
            return true;
        var value = device.GetAttributeValue<OptionSetValue>("new_systemoperacyjny")?.Value;
        return platform.Equals("Android", StringComparison.OrdinalIgnoreCase)
            ? value == 100000001
            : platform.Equals("iOS", StringComparison.OrdinalIgnoreCase) && value == 100000000;
    }

    private static void ValidateCampaign(CreateNotificationCampaignRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 120)
            throw new ArgumentException("Title is required and must be at most 120 characters.");
        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 4000)
            throw new ArgumentException("Message is required and must be at most 4000 characters.");
        if (!new[] { "all", "contact", "contacts" }.Contains(request.Audience, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Audience must be all, contact, or contacts.");
        if (!new[] { "all", "Android", "iOS" }.Contains(request.Platform ?? "all", StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Platform must be all, Android, or iOS.");
        if (request.Audience.Equals("contact", StringComparison.OrdinalIgnoreCase) && request.ContactId == null)
            throw new ArgumentException("ContactId is required for a single-contact campaign.");
        if (request.Audience.Equals("contacts", StringComparison.OrdinalIgnoreCase)
            && (request.ContactIds == null || request.ContactIds.Count == 0 || request.ContactIds.Count > 10000))
            throw new ArgumentException("ContactIds must contain between 1 and 10000 contact IDs.");
    }

    private static NotificationInboxItem ToInboxItem(Entity record) => new()
    {
        Id = record.Id,
        Title = record.GetAttributeValue<string>("new_title") ?? string.Empty,
        Message = record.GetAttributeValue<string>("new_message") ?? string.Empty,
        Language = record.GetAttributeValue<string>("new_language") ?? string.Empty,
        DeepLink = record.GetAttributeValue<string>("new_deeplink") ?? string.Empty,
        CreatedUtc = record.GetAttributeValue<DateTime?>("new_createdutc") ?? record.GetAttributeValue<DateTime>("createdon"),
        IsRead = record.GetAttributeValue<bool?>("new_isread") ?? false
    };
}
