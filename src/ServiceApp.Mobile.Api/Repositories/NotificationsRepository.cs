using System.Globalization;
using System.Collections.Concurrent;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Extensions.Configuration;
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
}

public class NotificationsRepository : INotificationsRepository
{
    private const int StatusActive = 1;
    // CRM defines inactive device registrations with the custom status reason 100000000.\n    private const int StatusInactive = 100000000;

    private readonly ICrmClientFactory _crmFactory;
    private readonly ILocalizationService _localization;
    private readonly IConfiguration _configuration;
    private readonly ILogger<NotificationsRepository> _logger;
    private readonly ConcurrentDictionary<string, AttributeMetadata> _contactFieldMetadata = new(StringComparer.OrdinalIgnoreCase);

    public NotificationsRepository(
        ICrmClientFactory crmFactory,
        ILocalizationService localization,
        IConfiguration configuration,
        ILogger<NotificationsRepository> logger)
    {
        _crmFactory = crmFactory;
        _localization = localization;
        _configuration = configuration;
        _logger = logger;
    }

    public BaseOperationResult RegisterOrUpdateDevice(DeviceRegistration deviceRegistration, Guid contactId, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();

        if (deviceRegistration.IsActive)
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
                        new ConditionExpression("new_handle", ConditionOperator.Equal, deviceRegistration.Handle)
                    }
                }
            };

            var existing = service.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (existing != null)
            {
                var status = existing.GetAttributeValue<OptionSetValue>("statuscode")?.Value;
                if (status == StatusActive)
                {
                    UpdateContactDeviceMetadata(service, contactId, deviceRegistration);
                    return new BaseOperationResult(true);
                }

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

        if (deviceRegistration.IsActive)
            UpdateContactDeviceMetadata(service, contactId, deviceRegistration);

        return new BaseOperationResult(true);
    }

    private void UpdateContactDeviceMetadata(IOrganizationService service, Guid contactId, DeviceRegistration device)
    {
        var update = new Entity("contact", contactId);
        var osField = _configuration["NotificationAudience:OperatingSystemField"];
        var osVersionField = _configuration["NotificationAudience:OperatingSystemVersionField"];
        var appVersionField = _configuration["NotificationAudience:ServiceAppVersionField"];

        if (!string.IsNullOrWhiteSpace(osField))
            SetOperatingSystemContactField(service, update, osField,
                device.Platform == DevicePlatform.Android ? "Android" : "iOS");

        if (!string.IsNullOrWhiteSpace(osVersionField) && !string.IsNullOrWhiteSpace(device.OperatingSystemVersion))
            SetStringContactField(service, update, osVersionField, device.OperatingSystemVersion);

        if (!string.IsNullOrWhiteSpace(appVersionField) && !string.IsNullOrWhiteSpace(device.ServiceAppVersion))
            SetStringContactField(service, update, appVersionField, device.ServiceAppVersion);

        if (update.Attributes.Count > 0)
            service.Update(update);
    }

    private void SetOperatingSystemContactField(
        IOrganizationService service, Entity update, string fieldName, string operatingSystem)
    {
        try
        {
            var metadata = GetContactFieldMetadata(service, fieldName);
            if (metadata is StringAttributeMetadata)
            {
                update[fieldName] = operatingSystem;
                return;
            }

            if (metadata is not PicklistAttributeMetadata picklist)
            {
                _logger.LogWarning(
                    "Contact field {FieldName} is not a supported string or picklist field; skipping OS metadata update.",
                    fieldName);
                return;
            }

            var target = NormalizeOperatingSystem(operatingSystem);
            var option = picklist.OptionSet?.Options?.FirstOrDefault(candidate =>
                candidate.Label?.LocalizedLabels?.Any(label =>
                    NormalizeOperatingSystem(label.Label) == target) == true);

            if (option?.Value is int optionValue)
            {
                update[fieldName] = new OptionSetValue(optionValue);
                return;
            }

            _logger.LogWarning(
                "No {OperatingSystem} option exists in Contact picklist {FieldName}; the device registration will continue without changing that field.",
                operatingSystem, fieldName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not map Contact OS field {FieldName}; device registration will continue without changing that field.",
                fieldName);
        }
    }

    private void SetStringContactField(
        IOrganizationService service, Entity update, string fieldName, string value)
    {
        try
        {
            var metadata = GetContactFieldMetadata(service, fieldName);
            if (metadata is StringAttributeMetadata)
                update[fieldName] = value;
            else
                _logger.LogWarning(
                    "Contact field {FieldName} is not a string field; skipping device version metadata update.",
                    fieldName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not update Contact version field {FieldName}; device registration will continue.",
                fieldName);
        }
    }

    private AttributeMetadata GetContactFieldMetadata(IOrganizationService service, string fieldName)
    {
        return _contactFieldMetadata.GetOrAdd(fieldName, name =>
        {
            var response = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
            {
                EntityLogicalName = "contact",
                LogicalName = name,
                RetrieveAsIfPublished = true
            });
            return response.AttributeMetadata;
        });
    }

    private static string NormalizeOperatingSystem(string value)
    {
        var normalized = new string((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());

        if (normalized.Contains("android", StringComparison.Ordinal))
            return "android";
        if (normalized.Contains("ios", StringComparison.Ordinal)
            || normalized.Contains("iphone", StringComparison.Ordinal)
            || normalized.Contains("ipad", StringComparison.Ordinal)
            || normalized.Contains("apple", StringComparison.Ordinal))
            return "ios";
        return normalized;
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
