using System.Globalization;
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
    List<DeviceRegistration> GetUserDeviceRegistrationsForServiceOrder(Guid orderId);
}

public class NotificationsRepository : INotificationsRepository
{
    private const int StatusActive = 1;
    private const int StatusInactive = 100000000;

    private readonly ICrmClientFactory _crmFactory;
    private readonly ILocalizationService _localization;

    public NotificationsRepository(ICrmClientFactory crmFactory, ILocalizationService localization)
    {
        _crmFactory = crmFactory;
        _localization = localization;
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

    public List<DeviceRegistration> GetUserDeviceRegistrationsForServiceOrder(Guid orderId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_z")
        {
            ColumnSet = new ColumnSet("new_informacjawysanadofirmid"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId) }
            }
        };
        var accountLink = query.AddLink("account", "new_informacjawysanado", "accountid", JoinOperator.Inner);
        var contactLink = accountLink.AddLink("contact", "primarycontactid", "contactid", JoinOperator.Inner);
        var deviceLink = contactLink.AddLink("new_urzadzenia", "contactid", "new_kontakt", JoinOperator.Inner);
        deviceLink.Columns = new ColumnSet("new_handle", "new_idurzadzenia", "new_systemoperacyjny");
        deviceLink.EntityAlias = "device";
        deviceLink.LinkCriteria.AddCondition("statuscode", ConditionOperator.Equal, StatusActive);

        return service.RetrieveMultiple(query).Entities.Select(e => new DeviceRegistration
        {
            Handle = e.GetAttributeValue<AliasedValue>("device.new_handle")?.Value as string,
            DeviceId = e.GetAttributeValue<AliasedValue>("device.new_idurzadzenia")?.Value as string,
            Platform = (DevicePlatform)(((OptionSetValue)e.GetAttributeValue<AliasedValue>("device.new_systemoperacyjny")?.Value)?.Value ?? (int)DevicePlatform.Android),
            IsActive = true
        }).Where(d => !string.IsNullOrWhiteSpace(d.Handle)).ToList();
    }


}
