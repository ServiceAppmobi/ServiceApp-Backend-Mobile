using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using System.Security.Cryptography;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Infrastructure.Notifications;

namespace RoyalApps.Repositories;

public interface ICampaignNotificationsRepository
{
    NotificationInboxResponse GetInbox(Guid contactId, int page, int pageSize);
    bool MarkRead(Guid notificationId, Guid contactId);
    int CountPromotionRecipients(Guid providerContactId, double radiusKm);
    List<Guid> ResolvePromotionRecipients(Guid providerContactId, double radiusKm);
    Task<NotificationCampaignResult> DispatchPromotionAsync(Guid providerContactId, Guid? serviceId, string description, double radiusKm, int? maxRecipients, Guid campaignId, CultureInfo culture, CancellationToken cancellationToken = default, DateTimeOffset? expiresUtc = null);
    NotificationCampaignResult GetCampaignResult(Guid campaignId);
    Task<NotificationCampaignResult> CreateCampaignAsync(CreateNotificationCampaignRequest request, CancellationToken cancellationToken = default);
}

public sealed class CampaignNotificationsRepository : ICampaignNotificationsRepository
{
    private const int ActiveDeviceStatus = 1;
    private readonly ICrmClientFactory _crmFactory;
    private readonly INotificationPushDispatcher _pushDispatcher;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CampaignNotificationsRepository> _logger;

    public CampaignNotificationsRepository(ICrmClientFactory crmFactory, INotificationPushDispatcher pushDispatcher, IConfiguration configuration, ILogger<CampaignNotificationsRepository> logger)
    {
        _crmFactory = crmFactory;
        _pushDispatcher = pushDispatcher;
        _configuration = configuration;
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
        var items = service.RetrieveMultiple(query).Entities.Select(ToInboxItem).ToList();

        var unreadQuery = new QueryExpression("new_serviceappnotification")
        {
            ColumnSet = new ColumnSet("new_serviceappnotificationid"),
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
            record = service.Retrieve("new_serviceappnotification", notificationId, new ColumnSet("new_contact", "new_isread"));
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

    public async Task<NotificationCampaignResult> CreateCampaignAsync(CreateNotificationCampaignRequest request, CancellationToken cancellationToken = default)
    {
        ValidateCampaign(request);
        var service = _crmFactory.CreateOrganizationService();
        var targets = ResolveTargets(service, request);
        var campaignId = request.CampaignId ?? Guid.NewGuid();
        var created = 0;
        var isPromotion = request.PromotionProviderContactId.HasValue;

        var existingQuery = new QueryExpression("new_serviceappnotification")
        {
            ColumnSet = new ColumnSet("new_contact", "new_pushstatus"),
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        existingQuery.Criteria.AddCondition("new_campaignid", ConditionOperator.Equal, campaignId.ToString("D"));
        var existingByContact = RetrieveAll(service, existingQuery)
            .Where(e => e.GetAttributeValue<EntityReference>("new_contact") != null)
            .GroupBy(e => e.GetAttributeValue<EntityReference>("new_contact").Id)
            .ToDictionary(g => g.Key, g => g.First());

        // Re-use earlier recipient records and never expand a previously
        // paid campaign above its purchased quantity on a normal retry.
        if (isPromotion && request.PromotionMaxRecipients.HasValue)
        {
            var remaining = Math.Max(0, request.PromotionMaxRecipients.Value - existingByContact.Count);
            targets = targets.Where(existingByContact.ContainsKey)
                .Concat(targets.Where(id => !existingByContact.ContainsKey(id)).Take(remaining)).ToList();
        }

        foreach (var contactId in targets)
        {
            existingByContact.TryGetValue(contactId, out var existing);
            var pushStatus = existing?.GetAttributeValue<string>("new_pushstatus");
            if (string.Equals(pushStatus, "Accepted", StringComparison.OrdinalIgnoreCase)
                || (!isPromotion && string.Equals(pushStatus, "NoDevices", StringComparison.OrdinalIgnoreCase)))
                continue;

            var notificationId = existing?.Id ?? Guid.Empty;
            if (existing == null)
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
                    ["new_contact"] = new EntityReference("contact", contactId),
                    ["new_campaignid"] = campaignId.ToString("D"),
                    ["new_pushstatus"] = "Pending",
                    ["new_pushacceptedcount"] = 0,
                    ["new_pushfailedcount"] = 0
                };
                if (isPromotion)
                {
                    notification.Id = PromotionNotificationId(campaignId, contactId);
                    try { notificationId = service.Create(notification); created++; }
                    catch
                    {
                        // A concurrent retry may have created exactly this
                        // recipient record. Reuse it instead of duplicating.
                        var check = new QueryExpression("new_serviceappnotification") { ColumnSet = new ColumnSet("new_campaignid", "new_contact"), TopCount = 1 };
                        check.Criteria.AddCondition("new_serviceappnotificationid", ConditionOperator.Equal, notification.Id);
                        var prior = service.RetrieveMultiple(check).Entities.FirstOrDefault();
                        if (prior == null || prior.GetAttributeValue<string>("new_campaignid") != campaignId.ToString("D") ||
                            prior.GetAttributeValue<EntityReference>("new_contact")?.Id != contactId) throw;
                        notificationId = prior.Id;
                    }
                }
                else { notificationId = service.Create(notification); created++; }
            }

            if (isPromotion && !TryClaimPromotionPush(service, notificationId)) continue;
            var devices = GetActiveDevices(service, contactId, request.Platform);
            if (devices.Count == 0)
            {
                var noDevices = new Entity("new_serviceappnotification", notificationId)
                {
                    ["new_pushstatus"] = "NoDevices",
                    ["new_pushattemptedutc"] = DateTime.UtcNow
                };
                service.Update(noDevices);
                continue;
            }

            var acceptedForContact = 0;
            var failedForContact = 0;
            foreach (var device in devices)
            {
                var accepted = await _pushDispatcher.SendAsync(
                    device, request.Title.Trim(), request.Message.Trim(), request.DeepLink ?? string.Empty,
                    notificationId, campaignId, cancellationToken);
                if (accepted) acceptedForContact++;
                else failedForContact++;
            }

            var pushUpdate = new Entity("new_serviceappnotification", notificationId)
            {
                ["new_pushstatus"] = acceptedForContact > 0 ? "Accepted" : "Failed",
                ["new_pushacceptedcount"] = acceptedForContact,
                ["new_pushfailedcount"] = failedForContact,
                ["new_pushattemptedutc"] = DateTime.UtcNow
            };
            service.Update(pushUpdate);
        }

        var result = GetCampaignResult(campaignId);
        if (!isPromotion) result.InboxRecordsCreated = created;
        return result;
    }

    private static Guid PromotionNotificationId(Guid campaignId, Guid contactId)
    {
        var key = System.Text.Encoding.UTF8.GetBytes($"serviceapp-promotion:{campaignId:D}:{contactId:D}");
        return new Guid(SHA256.HashData(key).AsSpan(0, 16));
    }

    private static bool TryClaimPromotionPush(IOrganizationService service, Guid notificationId)
    {
        // Optimistic Dataverse concurrency prevents two API tasks from
        // sending the same promotion at once. A stale claim can be retried.
        var record = service.Retrieve("new_serviceappnotification", notificationId,
            new ColumnSet("new_pushstatus", "new_pushattemptedutc", "versionnumber"));
        var status = record.GetAttributeValue<string>("new_pushstatus");
        if (status == "Accepted") return false;
        if (status == "Sending" && record.GetAttributeValue<DateTime?>("new_pushattemptedutc") > DateTime.UtcNow.AddMinutes(-15))
            return false;
        var version = record.RowVersion ?? record.GetAttributeValue<long?>("versionnumber")?.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(version)) throw new InvalidOperationException("Promotion notification concurrency version is missing.");
        var update = new Entity("new_serviceappnotification", notificationId)
        {
            RowVersion = version,
            ["new_pushstatus"] = "Sending",
            ["new_pushattemptedutc"] = DateTime.UtcNow
        };
        try
        {
            service.Execute(new UpdateRequest { Target = update, ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches });
            return true;
        }
        catch (System.ServiceModel.FaultException<OrganizationServiceFault>)
        {
            var latest = service.Retrieve("new_serviceappnotification", notificationId, new ColumnSet("new_pushstatus"));
            if (latest.GetAttributeValue<string>("new_pushstatus") is "Accepted" or "Sending") return false;
            throw;
        }
    }

    public NotificationCampaignResult GetCampaignResult(Guid campaignId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_serviceappnotification")
        {
            ColumnSet = new ColumnSet("new_contact", "new_pushstatus", "new_pushacceptedcount", "new_pushfailedcount")
        };
        query.Criteria.AddCondition("new_campaignid", ConditionOperator.Equal, campaignId.ToString("D"));
        var records = RetrieveAll(service, query)
            .Where(x => x.GetAttributeValue<EntityReference>("new_contact") != null)
            .GroupBy(x => x.GetAttributeValue<EntityReference>("new_contact").Id)
            .Select(g => g.OrderByDescending(x => x.GetAttributeValue<int?>("new_pushacceptedcount") ?? 0).First())
            .ToList();
        return new NotificationCampaignResult
        {
            CampaignId = campaignId,
            TargetedContacts = records.Count,
            InboxRecordsCreated = records.Count,
            PushAccepted = records.Sum(x => x.GetAttributeValue<int?>("new_pushacceptedcount") ?? 0),
            PushFailed = records.Sum(x => x.GetAttributeValue<int?>("new_pushfailedcount") ?? 0),
            AcceptedContacts = records.Count(x => (x.GetAttributeValue<int?>("new_pushacceptedcount") ?? 0) > 0),
            FailedContacts = records.Count(x => x.GetAttributeValue<string>("new_pushstatus") == "Failed"),
            NoDeviceContacts = records.Count(x => x.GetAttributeValue<string>("new_pushstatus") == "NoDevices")
        };
    }

    private static List<Entity> RetrieveAll(IOrganizationService service, QueryExpression query)
    {
        query.PageInfo = new PagingInfo { PageNumber = 1, Count = 5000 };
        var results = new List<Entity>();
        while (true)
        {
            var page = service.RetrieveMultiple(query);
            results.AddRange(page.Entities);
            if (!page.MoreRecords) return results;
            query.PageInfo.PageNumber++;
            query.PageInfo.PagingCookie = page.PagingCookie;
        }
    }

    public int CountPromotionRecipients(Guid providerContactId, double radiusKm) =>
        ResolvePromotionRecipients(providerContactId, radiusKm).Count;

    // Single source of truth for Promote My Services audience selection.
    // Both the preview count and the actual campaign dispatch call this resolver.
    public List<Guid> ResolvePromotionRecipients(Guid providerContactId, double radiusKm)
    {
        if (providerContactId == Guid.Empty || !double.IsFinite(radiusKm) || radiusKm < 1d || radiusKm > 20015.1d)
            throw new ArgumentOutOfRangeException(nameof(radiusKm), "Promotion radius must be between 1 and 20015.1 km.");

        var service = _crmFactory.CreateOrganizationService();
        Entity provider;
        try
        {
            provider = service.Retrieve("contact", providerContactId, new ColumnSet("new_latgeo", "new_lnggeo"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to load promotion provider location for contact {ContactId}", providerContactId);
            return new List<Guid>();
        }

        var originLat = ReadCoordinate(provider, "new_latgeo");
        var originLng = ReadCoordinate(provider, "new_lnggeo");
        if (!IsValidCoordinate(originLat, originLng)) return new List<Guid>();

        // Only active contacts with an active registered push device are
        // billable promotion candidates. Optional CRM consent mapping further
        // restricts this audience when a dedicated preference field exists.
        var contactsQuery = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid", "new_latgeo", "new_lnggeo"),
            Distinct = true,
            PageInfo = new PagingInfo { PageNumber = 1, Count = 5000, ReturnTotalRecordCount = false },
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        contactsQuery.Criteria.AddCondition("new_latgeo", ConditionOperator.NotNull);
        contactsQuery.Criteria.AddCondition("new_lnggeo", ConditionOperator.NotNull);
        contactsQuery.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        var consentField = _configuration["NotificationAudience:PromotionConsentField"];
        if (!string.IsNullOrWhiteSpace(consentField))
            contactsQuery.Criteria.AddCondition(consentField, ConditionOperator.Equal, true);
        var deviceLink = contactsQuery.AddLink("new_urzadzenia", "contactid", "new_kontakt", JoinOperator.Inner);
        deviceLink.LinkCriteria.AddCondition("statuscode", ConditionOperator.Equal, ActiveDeviceStatus);
        deviceLink.LinkCriteria.AddCondition("new_handle", ConditionOperator.NotNull);
        contactsQuery.AddOrder("contactid", OrderType.Ascending);

        // Distances are kept so callers can take the nearest N (paid promotion
        // quantity) instead of an arbitrary subset.
        var eligibleContacts = new Dictionary<Guid, double>();
        var originLatitude = originLat!.Value;
        var originLongitude = originLng!.Value;
        while (true)
        {
            var page = service.RetrieveMultiple(contactsQuery);
            foreach (var contact in page.Entities)
            {
                if (contact.Id == providerContactId || eligibleContacts.ContainsKey(contact.Id))
                    continue;

                var latitude = ReadCoordinate(contact, "new_latgeo");
                var longitude = ReadCoordinate(contact, "new_lnggeo");
                if (!IsValidCoordinate(latitude, longitude)) continue;

                var distance = DistanceKm(originLatitude, originLongitude, latitude!.Value, longitude!.Value);
                if (distance <= radiusKm) eligibleContacts[contact.Id] = distance;
            }

            if (!page.MoreRecords) break;
            contactsQuery.PageInfo.PageNumber++;
            contactsQuery.PageInfo.PagingCookie = page.PagingCookie;
        }

        return eligibleContacts
            .OrderBy(kv => kv.Value)
            .Select(kv => kv.Key)
            .ToList();
    }

    public async Task<NotificationCampaignResult> DispatchPromotionAsync(
        Guid providerContactId, Guid? serviceId, string description, double radiusKm,
        int? maxRecipients, Guid campaignId, CultureInfo culture, CancellationToken cancellationToken = default,
        DateTimeOffset? expiresUtc = null)
    {
        if (!serviceId.HasValue || serviceId.Value == Guid.Empty)
            throw new ArgumentException("A promoted service is required.");
        var expiration = expiresUtc ?? DateTimeOffset.UtcNow.AddDays(5);
        if (expiration <= DateTimeOffset.UtcNow)
            throw new ArgumentException("Promotion has expired.");
        var service = _crmFactory.CreateOrganizationService();

        var provider = service.Retrieve("contact", providerContactId, new ColumnSet("firstname", "lastname"));
        var providerName = string.Join(" ", new[]
        {
            provider.GetAttributeValue<string>("firstname"),
            provider.GetAttributeValue<string>("lastname")
        }.Where(x => !string.IsNullOrWhiteSpace(x)));

        string serviceName = null;
        if (serviceId.HasValue)
        {
            try
            {
                var subject = service.Retrieve("subject", serviceId.Value, new ColumnSet("title"));
                serviceName = subject.GetAttributeValue<string>("title");
                var translations = DictionariesRepository.GetSubjectTranslations(
                    service, DictionariesRepository.GetLanguageOptionValue(culture));
                if (translations.TryGetValue(serviceId.Value, out var translated) && !string.IsNullOrWhiteSpace(translated))
                    serviceName = translated;
            }
            catch { /* service name is cosmetic; fall back to generic title */ }
        }
        if (string.IsNullOrWhiteSpace(serviceName)) serviceName = "Usługa";
        if (string.IsNullOrWhiteSpace(providerName)) providerName = "ServiceApp";

        var detail = (description ?? string.Empty).Trim();
        var title = serviceName.Length > 120 ? serviceName[..120] : serviceName;
        var message = string.IsNullOrEmpty(detail)
            ? $"{providerName}: {serviceName}."
            : $"{providerName}: {serviceName}. {detail}";
        if (message.Length > 4000) message = message[..4000];

        return await CreateCampaignAsync(new CreateNotificationCampaignRequest
        {
            CampaignId = campaignId,
            Audience = "all",
            Platform = "all",
            Title = title,
            Message = message,
            Language = "all",
            DeepLink = PromotionLink.Create(providerContactId, serviceId.Value, expiration),
            PromotionProviderContactId = providerContactId,
            PromotionRadiusKm = radiusKm,
            PromotionMaxRecipients = maxRecipients
        }, cancellationToken);
    }

    private static double? ReadCoordinate(Entity entity, string attributeName)
    {
        if (!entity.Attributes.TryGetValue(attributeName, out var raw) || raw == null) return null;
        if (raw is double d) return d;
        if (raw is decimal m) return (double)m;
        if (raw is int i) return i;
        if (raw is long l) return l;
        var text = Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Replace(',', '.');
        return double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static double? ReadAliasedCoordinate(Entity entity, string attributeName)
    {
        var value = entity.GetAttributeValue<AliasedValue>(attributeName)?.Value;
        if (value == null) return null;
        if (value is double d) return d;
        if (value is decimal m) return (double)m;
        if (value is int i) return i;
        if (value is long l) return l;
        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Replace(',', '.');
        return double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static bool IsValidCoordinate(double? latitude, double? longitude) =>
        latitude.HasValue && longitude.HasValue
        && double.IsFinite(latitude.Value) && double.IsFinite(longitude.Value)
        && latitude.Value >= -90d && latitude.Value <= 90d
        && longitude.Value >= -180d && longitude.Value <= 180d;

    private static double DistanceKm(double latitude1, double longitude1, double latitude2, double longitude2)
    {
        const double earthRadiusKm = 6371.0088d;
        var lat1 = latitude1 * Math.PI / 180d;
        var lat2 = latitude2 * Math.PI / 180d;
        var deltaLat = (latitude2 - latitude1) * Math.PI / 180d;
        var deltaLng = (longitude2 - longitude1) * Math.PI / 180d;
        var a = Math.Pow(Math.Sin(deltaLat / 2d), 2d)
            + Math.Cos(lat1) * Math.Cos(lat2) * Math.Pow(Math.Sin(deltaLng / 2d), 2d);
        return earthRadiusKm * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
    }

    private List<Guid> ResolveTargets(IOrganizationService service, CreateNotificationCampaignRequest request)
    {
        IEnumerable<Guid> requested;
        var isPromotionAudience = request.PromotionProviderContactId.HasValue || request.PromotionRadiusKm.HasValue;
        if (isPromotionAudience)
        {
            if (!request.PromotionProviderContactId.HasValue || !request.PromotionRadiusKm.HasValue)
                throw new ArgumentException("PromotionProviderContactId and PromotionRadiusKm must be supplied together.");
            if (!request.Audience.Equals("all", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Promotion campaigns must use Audience='all'; the radius resolver defines the complete audience.");
            requested = ResolvePromotionRecipients(request.PromotionProviderContactId.Value, request.PromotionRadiusKm.Value);
            if (request.PromotionMaxRecipients.HasValue)
                requested = requested.Take(Math.Max(1, request.PromotionMaxRecipients.Value));
        }
        else if (request.Audience.Equals("contact", StringComparison.OrdinalIgnoreCase))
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

        var targets = requested.Where(id => id != Guid.Empty).Distinct().Take(10000).ToList();
        var osVersionFilter = request.OperatingSystemVersion?.Trim();
        var appVersionFilter = request.ServiceAppVersion?.Trim();
        if (string.IsNullOrEmpty(osVersionFilter) && string.IsNullOrEmpty(appVersionFilter)) return targets;

        var osVersionField = _configuration["NotificationAudience:OperatingSystemVersionField"];
        var appVersionField = _configuration["NotificationAudience:ServiceAppVersionField"];
        if (!string.IsNullOrEmpty(osVersionFilter) && string.IsNullOrWhiteSpace(osVersionField))
            throw new InvalidOperationException("NotificationAudience:OperatingSystemVersionField must map the existing CRM OS Version field before filtering.");
        if (!string.IsNullOrEmpty(appVersionFilter) && string.IsNullOrWhiteSpace(appVersionField))
            throw new InvalidOperationException("NotificationAudience:ServiceAppVersionField must map the existing CRM ServiceApp Version field before filtering.");

        var columns = new ColumnSet(new[] { osVersionField, appVersionField }.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray());
        return targets.Where(contactId =>
        {
            var contact = service.Retrieve("contact", contactId, columns);
            var osMatches = string.IsNullOrEmpty(osVersionFilter)
                || string.Equals(contact.GetAttributeValue<string>(osVersionField), osVersionFilter, StringComparison.OrdinalIgnoreCase);
            var appMatches = string.IsNullOrEmpty(appVersionFilter)
                || string.Equals(contact.GetAttributeValue<string>(appVersionField), appVersionFilter, StringComparison.OrdinalIgnoreCase);
            return osMatches && appMatches;
        }).ToList();
    }

    private static List<DeviceRegistration> GetActiveDevices(IOrganizationService service, Guid contactId, string platform)
    {
        var query = new QueryExpression("new_urzadzenia")
        {
            ColumnSet = new ColumnSet("new_handle", "new_idurzadzenia", "new_systemoperacyjny"),
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("new_kontakt", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("statuscode", ConditionOperator.Equal, ActiveDeviceStatus);
        return service.RetrieveMultiple(query).Entities
            .Where(d => PlatformMatches(d, platform))
            .Select(d => new DeviceRegistration
            {
                Handle = d.GetAttributeValue<string>("new_handle"),
                DeviceId = d.GetAttributeValue<string>("new_idurzadzenia"),
                Platform = (DevicePlatform)(d.GetAttributeValue<OptionSetValue>("new_systemoperacyjny")?.Value ?? (int)DevicePlatform.Android),
                IsActive = true
            })
            .Where(d => !string.IsNullOrWhiteSpace(d.Handle))
            .ToList();
    }

    private static bool PlatformMatches(Entity device, string platform)
    {
        if (string.IsNullOrWhiteSpace(platform) || platform.Equals("all", StringComparison.OrdinalIgnoreCase))
            return true;
        var value = device.GetAttributeValue<OptionSetValue>("new_systemoperacyjny")?.Value;
        return platform.Equals("Android", StringComparison.OrdinalIgnoreCase)
            ? value == (int)DevicePlatform.Android
            : platform.Equals("iOS", StringComparison.OrdinalIgnoreCase) && value == (int)DevicePlatform.IoS;
    }

    private static void ValidateCampaign(CreateNotificationCampaignRequest request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        request.Audience = string.IsNullOrWhiteSpace(request.Audience) ? "all" : request.Audience.Trim();
        request.Platform = string.IsNullOrWhiteSpace(request.Platform) ? "all" : request.Platform.Trim();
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
