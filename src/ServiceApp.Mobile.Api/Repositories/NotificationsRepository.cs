using System.Globalization;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Newtonsoft.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Infrastructure.Localization;

namespace RoyalApps.Repositories;

public interface INotificationsRepository
{
    BaseOperationResult RegisterOrUpdateDevice(DeviceRegistration deviceRegistration, Guid contactId, CultureInfo culture);
    BaseOperationResult DeleteDevice(string deviceId, Guid contactId, CultureInfo culture);
    List<DeviceRegistration> GetUserDeviceRegistrations(Guid contactId);
    Task<int> SendServicePromotionPushAsync(Guid providerContactId, Guid serviceId, IEnumerable<Guid> recipientIds, string description, DateTime validUntil, Guid promotionId, CultureInfo culture, CancellationToken ct = default);
    bool IsServicePromotionPushConfigured();
    bool HasActivePromotionRecipientDevice(IEnumerable<Guid> recipientIds);
    HashSet<Guid> GetActivePromotionRecipientIds(IEnumerable<Guid> recipientIds);
}

public class NotificationsRepository : INotificationsRepository
{
    private const int StatusActive = 1;
    private const int StatusInactive = 2;

    private readonly ICrmClientFactory _crmFactory;
    private readonly ILocalizationService _localization;
    private readonly IConfiguration _configuration;
    private static readonly object FirebaseSync = new();
    private static FirebaseMessaging _firebaseMessaging;

    public NotificationsRepository(ICrmClientFactory crmFactory, ILocalizationService localization, IConfiguration configuration)
    {
        _crmFactory = crmFactory;
        _localization = localization;
        _configuration = configuration;
    }

    public BaseOperationResult RegisterOrUpdateDevice(DeviceRegistration deviceRegistration, Guid contactId, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();

        if (deviceRegistration.IsActive)
        {
            // Keep the Contact's summary fields current while preserving each device
            // as its own record in new_urzadzenia. Missing custom Contact columns are
            // tolerated until the administrator creates them in Dataverse.
            UpdateContactDeviceMetadata(service, contactId, deviceRegistration);
            var query = new QueryExpression("new_urzadzenia")
            {
                ColumnSet = new ColumnSet("new_urzadzeniaid", "statuscode"),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("new_kontakt", ConditionOperator.Equal, contactId),
                        new ConditionExpression("new_handle", ConditionOperator.Equal, deviceRegistration.Handle)
                    }
                }
            };

            var existing = service.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (existing != null)
            {
                var status = existing.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
                if (status == StatusActive)
                    return new BaseOperationResult(true);

                existing["statuscode"] = new OptionSetValue(StatusActive);
                service.Update(existing);
            }
            else
            {
                var registration = new Entity("new_urzadzenia")
                {
                    ["new_kontakt"] = new EntityReference("contact", contactId),
                    ["new_idurzadzenia"] = deviceRegistration.DeviceId,
                    ["new_systemoperacyjny"] = new OptionSetValue((int)deviceRegistration.Platform),
                    ["new_handle"] = deviceRegistration.Handle,
                    ["statuscode"] = new OptionSetValue(StatusActive)
                };
                service.Create(registration);
            }
        }
        else
        {
            var query = new QueryExpression("new_urzadzenia")
            {
                ColumnSet = new ColumnSet("new_urzadzeniaid", "statuscode"),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("new_kontakt", ConditionOperator.Equal, contactId),
                        new ConditionExpression("new_handle", ConditionOperator.Equal, deviceRegistration.Handle),
                        new ConditionExpression("statuscode", ConditionOperator.Equal, StatusActive)
                    }
                }
            };

            var existing = service.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (existing != null)
            {
                existing["statuscode"] = new OptionSetValue(StatusInactive);
                service.Update(existing);
            }
        }

        return new BaseOperationResult(true);
    }

    private static void UpdateContactDeviceMetadata(
        IOrganizationService service, Guid contactId, DeviceRegistration deviceRegistration)
    {
        var contact = new Entity("contact", contactId)
        {
            ["new_mobilos"] = new OptionSetValue((int)deviceRegistration.Platform)
        };
        if (!string.IsNullOrWhiteSpace(deviceRegistration.OperatingSystemVersion))
            contact["new_wersjasystemu"] = deviceRegistration.OperatingSystemVersion.Trim();
        if (!string.IsNullOrWhiteSpace(deviceRegistration.ServiceAppVersion))
            contact["new_wersjaserviceapp"] = deviceRegistration.ServiceAppVersion.Trim();

        try
        {
            service.Update(contact);
        }
        catch (Exception ex) when (IsMissingContactMetadataColumn(ex))
        {
            // Dataverse rejects the whole update if any not-yet-created custom
            // column is present. Retry independently so already-created columns
            // can still be populated before the full schema is available.
            UpdateContactMetadataField(service, contactId, "new_mobilos",
                new OptionSetValue((int)deviceRegistration.Platform));
            if (!string.IsNullOrWhiteSpace(deviceRegistration.OperatingSystemVersion))
                UpdateContactMetadataField(service, contactId, "new_wersjasystemu",
                    deviceRegistration.OperatingSystemVersion.Trim());
            if (!string.IsNullOrWhiteSpace(deviceRegistration.ServiceAppVersion))
                UpdateContactMetadataField(service, contactId, "new_wersjaserviceapp",
                    deviceRegistration.ServiceAppVersion.Trim());
        }
    }

    private static void UpdateContactMetadataField(
        IOrganizationService service, Guid contactId, string attributeName, object value)
    {
        try
        {
            var contact = new Entity("contact", contactId) { [attributeName] = value };
            service.Update(contact);
        }
        catch (Exception ex) when (IsMissingContactMetadataColumn(ex))
        {
            // This particular custom column has not been created in Dataverse yet.
        }
    }

    private static bool IsMissingContactMetadataColumn(Exception exception)
    {
        var message = exception.ToString();
        var knownColumns = new[] { "new_mobilos", "new_wersjasystemu", "new_wersjaserviceapp" };
        return knownColumns.Any(column => message.Contains(column, StringComparison.OrdinalIgnoreCase))
            && (message.Contains("attribute", StringComparison.OrdinalIgnoreCase)
                || message.Contains("metadata", StringComparison.OrdinalIgnoreCase)
                || message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
    }

    public BaseOperationResult DeleteDevice(string deviceId, Guid contactId, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_urzadzenia")
        {
            ColumnSet = new ColumnSet("new_urzadzeniaid", "statuscode"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_kontakt", ConditionOperator.Equal, contactId),
                    new ConditionExpression("new_idurzadzenia", ConditionOperator.Equal, deviceId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, StatusActive)
                }
            }
        };

        var registration = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        if (registration == null)
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E279,
                Message = _localization.GetErrorCode($"E{CommonConsts.E279}", culture)
            });
        }

        registration["statuscode"] = new OptionSetValue(StatusInactive);
        service.Update(registration);
        return new BaseOperationResult(true);
    }

    public bool HasActivePromotionRecipientDevice(IEnumerable<Guid> recipientIds) =>
        GetActivePromotionRecipientIds(recipientIds).Count > 0;

    public HashSet<Guid> GetActivePromotionRecipientIds(IEnumerable<Guid> recipientIds)
    {
        var ids = (recipientIds ?? Enumerable.Empty<Guid>()).Where(x => x != Guid.Empty).Distinct().ToArray();
        var active = new HashSet<Guid>();
        if (ids.Length == 0)
            return active;

        var service = _crmFactory.CreateOrganizationService();
        foreach (var batch in ids.Chunk(500))
        {
            var query = new QueryExpression("new_urzadzenia")
            {
                ColumnSet = new ColumnSet("new_kontakt"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("new_kontakt", ConditionOperator.In, batch.Cast<object>().ToArray()),
                        new ConditionExpression("new_systemoperacyjny", ConditionOperator.Equal, (int)DevicePlatform.Android),
                        new ConditionExpression("statuscode", ConditionOperator.Equal, StatusActive),
                        new ConditionExpression("new_handle", ConditionOperator.NotNull),
                        new ConditionExpression("new_handle", ConditionOperator.NotEqual, string.Empty)
                    }
                },
                PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 }
            };

            EntityCollection page;
            do
            {
                page = service.RetrieveMultiple(query);
                foreach (var device in page.Entities)
                {
                    var contact = device.GetAttributeValue<EntityReference>("new_kontakt");
                    if (contact != null)
                        active.Add(contact.Id);
                }
                if (page.MoreRecords)
                {
                    query.PageInfo.PageNumber++;
                    query.PageInfo.PagingCookie = page.PagingCookie;
                }
            } while (page.MoreRecords);
        }

        return active;
    }

    public async Task<int> SendServicePromotionPushAsync(
        Guid providerContactId, Guid serviceId, IEnumerable<Guid> recipientIds, string description,
        DateTime validUntil, Guid promotionId, CultureInfo culture, CancellationToken ct = default)
    {
        var recipients = (recipientIds ?? Enumerable.Empty<Guid>()).Where(x => x != Guid.Empty).Distinct().ToList();
        if (recipients.Count == 0)
            return 0;

        var service = _crmFactory.CreateOrganizationService();
        var provider = service.Retrieve("contact", providerContactId, new ColumnSet("firstname", "lastname"));
        var subject = service.Retrieve("subject", serviceId, new ColumnSet("title"));
        var providerName = string.Join(" ", new[]
        {
            provider.GetAttributeValue<string>("firstname"),
            provider.GetAttributeValue<string>("lastname")
        }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var serviceName = subject.GetAttributeValue<string>("title") ?? string.Empty;

        try
        {
            var language = DictionariesRepository.GetLanguageOptionValue(culture);
            var translationQuery = new QueryExpression("new_tematy_tlumaczenia")
            {
                ColumnSet = new ColumnSet("new_tlumaczenie"),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("new_temat", ConditionOperator.Equal, serviceId),
                        new ConditionExpression("new_jezyk", ConditionOperator.Equal, language)
                    }
                }
            };
            var translation = service.RetrieveMultiple(translationQuery).Entities.FirstOrDefault()
                ?.GetAttributeValue<string>("new_tlumaczenie");
            if (!string.IsNullOrWhiteSpace(translation))
                serviceName = translation;
        }
        catch
        {
            // The subject title is the safe fallback when no localized subject exists.
        }

        var messageText = string.IsNullOrWhiteSpace(description)
            ? $"{providerName}: {serviceName}"
            : $"{providerName}: {serviceName}. {description.Trim()}";
        var payload = JsonConvert.SerializeObject(new
        {
            promotionId,
            serviceId,
            serviceName,
            providerContactId,
            providerName,
            description = description ?? string.Empty,
            validUntil
        });
        var messaging = GetFirebaseMessaging();
        var deliveredRecipients = 0;
        foreach (var recipientId in recipients)
        {
            ct.ThrowIfCancellationRequested();
            var devices = GetUserDeviceRegistrations(recipientId)
                .Where(device => device.Platform == DevicePlatform.Android && !string.IsNullOrWhiteSpace(device.Handle))
                .ToList();
            var recipientDelivered = false;
            foreach (var device in devices)
            {
                try
                {
                    var result = await messaging.SendAsync(new Message
                    {
                        Token = device.Handle,
                        Data = new Dictionary<string, string>
                        {
                            ["alert"] = messageText,
                            ["ServicePromotion"] = payload
                        },
                        Notification = new FirebaseAdmin.Messaging.Notification
                        {
                            Title = string.IsNullOrWhiteSpace(serviceName) ? providerName : serviceName,
                            Body = messageText
                        }
                    }, ct);
                    if (!string.IsNullOrWhiteSpace(result))
                        recipientDelivered = true;
                }
                catch
                {
                    // One expired or invalid device token must not stop delivery to other recipients.
                }
            }

            if (recipientDelivered)
                deliveredRecipients++;
        }
        return deliveredRecipients;
    }

    public bool IsServicePromotionPushConfigured()
    {
        var serviceAccountJson = _configuration["Firebase:ServiceAccountJson"];
        if (!string.IsNullOrWhiteSpace(serviceAccountJson))
        {
            try
            {
                _ = GoogleCredential.FromJson(serviceAccountJson);
                return true;
            }
            catch
            {
                return false;
            }
        }

        var path = _configuration["AppSettings:FirebaseCredentialsPath"]
            ?? _configuration["Firebase:CredentialsPath"]
            ?? _configuration["FirebaseCredentialsPath"];
        if (string.IsNullOrWhiteSpace(path) || path.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var fullPath = Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
            if (!File.Exists(fullPath))
                return false;
            _ = GoogleCredential.FromFile(fullPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private FirebaseMessaging GetFirebaseMessaging()
    {
        if (_firebaseMessaging != null)
            return _firebaseMessaging;

        lock (FirebaseSync)
        {
            if (_firebaseMessaging != null)
                return _firebaseMessaging;

            GoogleCredential credential;
            var serviceAccountJson = _configuration["Firebase:ServiceAccountJson"];
            if (!string.IsNullOrWhiteSpace(serviceAccountJson))
            {
                credential = GoogleCredential.FromJson(serviceAccountJson);
            }
            else
            {
                var path = _configuration["AppSettings:FirebaseCredentialsPath"]
                    ?? _configuration["Firebase:CredentialsPath"]
                    ?? _configuration["FirebaseCredentialsPath"];
                if (string.IsNullOrWhiteSpace(path) || path.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Firebase service-account JSON or credentials path is not configured.");

                var fullPath = Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
                if (!File.Exists(fullPath))
                    throw new FileNotFoundException("Firebase service-account credentials file was not found.", fullPath);
                credential = GoogleCredential.FromFile(fullPath);
            }

            FirebaseApp app;
            try { app = FirebaseApp.DefaultInstance; }
            catch (InvalidOperationException) { app = null; }
            if (app == null)
                app = FirebaseApp.Create(new AppOptions { Credential = credential });
            _firebaseMessaging = FirebaseMessaging.GetMessaging(app);
            return _firebaseMessaging;
        }
    }

    public List<DeviceRegistration> GetUserDeviceRegistrations(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_urzadzenia")
        {
            ColumnSet = new ColumnSet("new_handle", "new_idurzadzenia", "new_systemoperacyjny"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_kontakt", ConditionOperator.Equal, contactId),
                    new ConditionExpression("statuscode", ConditionOperator.Equal, StatusActive)
                }
            }
        };

        var entities = service.RetrieveMultiple(query).Entities;
        return entities.Select(e => new DeviceRegistration
        {
            Handle = e.GetAttributeValue<string>("new_handle"),
            DeviceId = e.GetAttributeValue<string>("new_idurzadzenia"),
            Platform = (DevicePlatform)(e.GetAttributeValue<OptionSetValue>("new_systemoperacyjny")?.Value ?? (int)DevicePlatform.Android),
            IsActive = true
        }).ToList();
    }
}
