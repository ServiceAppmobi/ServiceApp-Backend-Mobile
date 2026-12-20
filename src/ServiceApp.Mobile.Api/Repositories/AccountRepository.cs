using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Infrastructure.Crm;
using Stripe;

namespace RoyalApps.Repositories;

public interface IAccountRepository
{
    UserProfileExtend GetUserData(Guid contactId, CultureInfo culture);
    UserProfileExtend GetUserDataByPhone(string phoneNumber);
    BaseOperationResult UpdateUserData(Guid contactId, UserProfileExtend profile, CultureInfo culture);
    BaseOperationResult DeleteContact(Guid contactId);
    BaseOperationResult UploadUserPhoto(Guid contactId, string imageBase64);
    BaseOperationResult DeleteUserPhoto(Guid contactId);
    ServiceEnabledResponse GetServiceEnabled(Guid contactId);
    Task<string> AddUserToStripeAsync(Guid contactId, CancellationToken ct = default);
}

public class AccountRepository : IAccountRepository
{
    private readonly ICrmClientFactory _crmFactory;
    private readonly IConfiguration _configuration;

    public AccountRepository(ICrmClientFactory crmFactory, IConfiguration configuration)
    {
        _crmFactory = crmFactory;
        _configuration = configuration;
    }

    public UserProfileExtend GetUserData(Guid contactId, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var cols = new ColumnSet(
            "contactid", "middlename", "firstname", "lastname", "emailaddress1",
            "mobilephone", "address1_line1", "address1_city",
            "address1_postalcode", "new_stanowisko", "entityimage");

        var entity = service.Retrieve("contact", contactId, cols);
        return MapContact(entity);
    }

    public UserProfileExtend GetUserDataByPhone(string phoneNumber)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet(
                "contactid", "middlename", "firstname", "lastname", "emailaddress1",
                "mobilephone", "address1_line1", "address1_city",
                "address1_postalcode", "new_stanowisko"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("mobilephone", ConditionOperator.Equal, phoneNumber) }
            }
        };

        var entity = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        return entity != null ? MapContact(entity) : null;
    }

    public BaseOperationResult UpdateUserData(Guid contactId, UserProfileExtend profile, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("contact", contactId);

        if (profile.FirstName != null) entity["firstname"] = profile.FirstName;
        if (profile.LastName != null) entity["lastname"] = profile.LastName;
        if (profile.Email != null) entity["emailaddress1"] = profile.Email;
        if (profile.Phone != null) entity["mobilephone"] = profile.Phone;
        if (profile.Address != null) entity["address1_line1"] = profile.Address;
        if (profile.City != null) entity["address1_city"] = profile.City;
        if (profile.PostalCode != null) entity["address1_postalcode"] = profile.PostalCode;

        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult DeleteContact(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("contact", contactId)
        {
            ["statecode"] = new OptionSetValue(1),
            ["statuscode"] = new OptionSetValue(2)
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult UploadUserPhoto(Guid contactId, string imageBase64)
    {
        var service = _crmFactory.CreateOrganizationService();
        var bytes = Convert.FromBase64String(imageBase64);
        var entity = new Entity("contact", contactId)
        {
            ["entityimage"] = bytes
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public BaseOperationResult DeleteUserPhoto(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("contact", contactId)
        {
            ["entityimage"] = null
        };
        service.Update(entity);
        return new BaseOperationResult(true);
    }

    public ServiceEnabledResponse GetServiceEnabled(Guid contactId)
    {
        return new ServiceEnabledResponse { ServiceEnabled = true };
    }

    public async Task<string> AddUserToStripeAsync(Guid contactId, CancellationToken ct = default)
    {
        var stripeKey = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(stripeKey) || stripeKey.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("StripeSecretKey is not configured.");
        }

        var profile = GetUserData(contactId, CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(profile.StripeCustomerId))
        {
            return profile.StripeCustomerId;
        }

        var client = new StripeClient(stripeKey);
        var customerService = new CustomerService(client);
        var customer = await customerService.CreateAsync(new CustomerCreateOptions
        {
            Email = profile.Email,
            Name = $"{profile.FirstName} {profile.LastName}".Trim(),
            Phone = profile.Phone
        }, cancellationToken: ct);

        return customer.Id;
    }

    private static UserProfileExtend MapContact(Entity entity)
    {
        var imageBytes = entity.GetAttributeValue<byte[]>("entityimage");
        return new UserProfileExtend
        {
            Id = entity.Id,
            Login = entity.GetAttributeValue<string>("middlename"),
            FirstName = entity.GetAttributeValue<string>("firstname"),
            LastName = entity.GetAttributeValue<string>("lastname"),
            Email = entity.GetAttributeValue<string>("emailaddress1"),
            Phone = entity.GetAttributeValue<string>("mobilephone"),
            Address = entity.GetAttributeValue<string>("address1_line1"),
            City = entity.GetAttributeValue<string>("address1_city"),
            PostalCode = entity.GetAttributeValue<string>("address1_postalcode"),
            AccountTypeId = entity.GetAttributeValue<OptionSetValue>("new_stanowisko")?.Value,
            PhotoBase64 = imageBytes != null ? Convert.ToBase64String(imageBytes) : null
        };
    }
}
