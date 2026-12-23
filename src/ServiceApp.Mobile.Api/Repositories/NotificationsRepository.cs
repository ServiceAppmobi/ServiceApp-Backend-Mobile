using System.Globalization;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Newtonsoft.Json;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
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
        // Resolve columns from the Contact table by the exact display labels shown
        // on the user's Contact form. Never assume publisher prefix/logical names.
        var metadataRequest = new RetrieveEntityRequest
        {
            LogicalName = "contact",
            EntityFilters = EntityFilters.Attributes,
            RetrieveAsIfPublished = true
        };
        var metadata = ((RetrieveEntityResponse)service.Execute(metadataRequest)).EntityMetadata;
        var attributes = metadata.Attributes ?? Array.Empty<AttributeMetadata>();

        var mobileOs = FindContactAttribute(attributes, "Mobile OS");
        var osVersion = FindContactAttribute(attributes, "OS version");
        var appVersion = FindContactAttribute(attributes, "ServiceApp version");

        var contact = new Entity("contact", contactId);
        contact[mobileOs.LogicalName] = BuildMobileOsValue(mobileOs, deviceRegistration.Platform);

        if (!string.IsNullOrWhiteSpace(deviceRegistration.OperatingSystemVersion))
        {
            EnsureStringColumn(osVersion, "OS version");
            contact[osVersion.LogicalName] = deviceRegistration.OperatingSystemVersion.Trim();
        }

        if (!string.IsNullOrWhiteSpace(deviceRegistration.ServiceAppVersion))
        {
            EnsureStringColumn(appVersion, "ServiceApp version");
            contact[appVersion.LogicalName] = deviceRegistration.ServiceAppVersion.Trim();
        }

        service.Update(contact);
    }

    private static AttributeMetadata FindContactAttribute(
        IEnumerable<AttributeMetadata> attributes, string displayName)
    {
        var matches = attributes.Where(attribute =>
            attribute.DisplayName?.LocalizedLabels?.Any(label =>
                string.Equals(label.Label?.Trim(), displayName, StringComparison.OrdinalIgnoreCase)) == true
            || string.Equals(attribute.DisplayName?.UserLocalizedLabel?.Label?.Trim(),
                displayName, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (matches.Length != 1)
            throw new InvalidOperationException(
                $"Expected exactly one Contact column with display name '{displayName}', but found {matches.Length}. " +
                "Publish the Contact customizations and verify the column display names.");

        return matches[0];
    }

    private static object BuildMobileOsValue(AttributeMetadata attribute, DevicePlatform platform)
    {
        var platformName = platform switch
        {
            DevicePlatform.Android => "Android",
            DevicePlatform.IoS => "iOS",
            _ => throw new InvalidOperationException(
                $"Unsupported mobile OS value '{platform}'. Only Android and iOS are supported.")
        };

        if (attribute is StringAttributeMetadata)
            return platformName;

        if (attribute is PicklistAttributeMetadata picklist)
        {
            var option = picklist.OptionSet?.Options?.FirstOrDefault(item =>
                item.Label?.LocalizedLabels?.Any(label =>
                    string.Equals(label.Label?.Trim(), platformName, StringComparison.OrdinalIgnoreCase)) == true
                || string.Equals(item.Label?.UserLocalizedLabel?.Label?.Trim(),
                    platformName, StringComparison.OrdinalIgnoreCase));

            if (option?.Value == null)
                throw new InvalidOperationException(
                    $"The Contact column '{attribute.LogicalName}' is a Choice column but has no '{platformName}' option.");

            return new OptionSetValue(option.Value.Value);
        }

        throw new InvalidOperationException(
            $"The Contact column '{attribute.LogicalName}' (Mobile OS) must be Text or Choice, " +
            $"but its Dataverse type is '{attribute.AttributeType}'.");
    }

    private static void EnsureStringColumn(AttributeMetadata attribute, string displayName)
    {
        if (attribute is not StringAttributeMetadata)
            throw new InvalidOperationException(
                $"The Contact column '{attribute.LogicalName}' ('{displayName}') must be a single-line Text column, " +
                $"but its Dataverse type is '{attribute.AttributeType}'.");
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
