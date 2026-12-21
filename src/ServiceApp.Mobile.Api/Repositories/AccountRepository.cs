using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Metadata;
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
    ServiceAreaModel GetServiceArea(Guid contactId);
    BaseOperationResult UpdateServiceArea(Guid contactId, double distanceKm);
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
    private readonly IUserDetailsRepository _userDetailsRepository;

    public AccountRepository(ICrmClientFactory crmFactory, IConfiguration configuration, IUserDetailsRepository userDetailsRepository)
    {
        _crmFactory = crmFactory;
        _configuration = configuration;
        _userDetailsRepository = userDetailsRepository;
    }

    public UserProfileExtend GetUserData(Guid contactId, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("contact", contactId, new ColumnSet(true));
        var profile = MapContact(entity);
        var countryRef = entity.GetAttributeValue<EntityReference>("new_kraj");
        if (countryRef != null)
        {
            try
            {
                var countryEntity = service.Retrieve("new_panstwo", countryRef.Id, new ColumnSet("new_aireceptionist"));
                profile.AiReceptionist = countryEntity.GetAttributeValue<bool?>("new_aireceptionist") == true;
            }
            catch
            {
                profile.AiReceptionist = false;
            }
        }
        return profile;
    }

    public UserProfileExtend GetUserDataByPhone(string phoneNumber)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet(
                "contactid", "middlename", "firstname", "lastname", "emailaddress1",
                "mobilephone", "new_ulica", "new_budynek", "new_miejscowosc",
                "new_kodpocztowy", "new_kraj", "new_stanowisko", "new_latgeo", "new_lnggeo"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("mobilephone", ConditionOperator.Equal, phoneNumber) }
            }
        };

        var entity = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        return entity != null ? MapContact(entity) : null;
    }


    public ServiceAreaModel GetServiceArea(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountQuery = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("new_obszardzialalnosci"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("primarycontactid", ConditionOperator.Equal, contactId) }
            }
        };
        var account = service.RetrieveMultiple(accountQuery).Entities.FirstOrDefault();
        if (account == null) return new ServiceAreaModel();
        var optionValue = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
        if (!optionValue.HasValue) return new ServiceAreaModel();
        var option = RetrieveBusinessAreaOptions(service)
            .FirstOrDefault(x => x.Value == optionValue.Value);
        var radius = option == null ? (double?)null : ParseRadiusKilometers(option.Label?.LocalizedLabels?.FirstOrDefault()?.Label);
        return new ServiceAreaModel { Distance = radius, RadiusKm = radius };
    }

    public BaseOperationResult UpdateServiceArea(Guid contactId, double distanceKm)
    {
        if (!double.IsFinite(distanceKm) || distanceKm < 1 || distanceKm > 100)
            return new BaseOperationResult(false, new RoyalApps.Areas.API.Models.ErrorMessage { Code = "service_area_invalid", Message = "Distance must be between 1 and 100 km." });

        var service = _crmFactory.CreateOrganizationService();
        var accountQuery = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("accountid"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("primarycontactid", ConditionOperator.Equal, contactId) }
            }
        };
        var account = service.RetrieveMultiple(accountQuery).Entities.FirstOrDefault();
        if (account == null)
            return new BaseOperationResult(false, new RoyalApps.Areas.API.Models.ErrorMessage { Code = "provider_account_not_found", Message = "Provider account was not found." });

        var options = RetrieveBusinessAreaOptions(service)
            .Select(x => new { Option = x, Radius = ParseRadiusKilometers(x.Label?.LocalizedLabels?.FirstOrDefault()?.Label) })
            .Where(x => x.Radius.HasValue)
            .OrderBy(x => Math.Abs(x.Radius.Value - distanceKm))
            .FirstOrDefault();
        if (options == null)
            return new BaseOperationResult(false, new RoyalApps.Areas.API.Models.ErrorMessage { Code = "service_area_options_unavailable", Message = "Service area options are not configured in CRM." });

        service.Update(new Entity("account", account.Id)
        {
            ["new_obszardzialalnosci"] = new OptionSetValue(options.Option.Value.Value)
        });
        return new BaseOperationResult(true);
    }

    private static OptionMetadata[] RetrieveBusinessAreaOptions(IOrganizationService service)
    {
        var request = new Microsoft.Xrm.Sdk.Messages.RetrieveAttributeRequest
        {
            EntityLogicalName = "account",
            LogicalName = "new_obszardzialalnosci",
            RetrieveAsIfPublished = true
        };
        var response = (Microsoft.Xrm.Sdk.Messages.RetrieveAttributeResponse)service.Execute(request);
        return ((Microsoft.Xrm.Sdk.Metadata.EnumAttributeMetadata)response.AttributeMetadata).OptionSet.Options.ToArray();
    }

    private static double? ParseRadiusKilometers(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(label, @"[0-9]+(?:[.,][0-9]+)?");
        return match.Success && double.TryParse(match.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    public BaseOperationResult UpdateUserData(Guid contactId, UserProfileExtend profile, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("contact", contactId);

        var firstName = profile.Name ?? profile.FirstName;
        if (firstName != null) entity["firstname"] = firstName;
        if (profile.LastName != null) entity["lastname"] = profile.LastName;
        if (profile.Email != null) entity["emailaddress1"] = profile.Email;
        if (profile.Phone != null) entity["mobilephone"] = profile.Phone;
        if (profile.Street != null) entity["new_ulica"] = profile.Street;
        if (profile.Number != null) entity["new_budynek"] = profile.Number;
        if (profile.City != null) entity["new_miejscowosc"] = profile.City;
        if (profile.PostalCode != null) entity["new_kodpocztowy"] = profile.PostalCode;
        if (Guid.TryParse(profile.CountryId, out var countryId))
            entity["new_kraj"] = new EntityReference("new_panstwo", countryId);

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
        var storedCustomerId = _userDetailsRepository.GetStripeCustomerIdByCrmContact(contactId);
        var client = new StripeClient(stripeKey);
        var customerService = new CustomerService(client);
        if (!string.IsNullOrWhiteSpace(storedCustomerId))
        {
            try
            {
                var existing = await customerService.GetAsync(storedCustomerId, cancellationToken: ct);
                if (existing != null) return existing.Id;
            }
            catch (StripeException ex) when (ex.StripeError?.Code == "resource_missing")
            {
                // Stored Stripe customer was deleted; create a replacement and relink below.
            }
        }

        var customer = await customerService.CreateAsync(new CustomerCreateOptions
        {
            Email = profile.Email,
            Name = $"{profile.Name} {profile.LastName}".Trim(),
            Phone = profile.Phone
        }, cancellationToken: ct);
        if (customer == null || string.IsNullOrWhiteSpace(customer.Id))
            throw new InvalidOperationException("Stripe did not return a customer id.");

        _userDetailsRepository.SaveStripeCustomerIdByCrmContact(contactId, customer.Id);
        return customer.Id;
    }

    private static UserProfileExtend MapContact(Entity entity)
    {
        var imageBytes = entity.GetAttributeValue<byte[]>("entityimage");
        var firstName = entity.GetAttributeValue<string>("firstname");
        var street = entity.GetAttributeValue<string>("new_ulica");
        var number = entity.GetAttributeValue<string>("new_budynek");
        var city = entity.GetAttributeValue<string>("new_miejscowosc");
        var postal = entity.GetAttributeValue<string>("new_kodpocztowy");
        var accountTypeVal = entity.GetAttributeValue<OptionSetValue>("new_stanowisko")?.Value;

        return new UserProfileExtend
        {
            UserId = entity.Id.ToString(),
            Id = entity.Id,
            Login = entity.GetAttributeValue<string>("middlename"),
            Name = firstName,
            FirstName = firstName,
            LastName = entity.GetAttributeValue<string>("lastname"),
            Email = entity.GetAttributeValue<string>("emailaddress1"),
            Phone = entity.GetAttributeValue<string>("mobilephone"),
            CountryId = entity.GetAttributeValue<EntityReference>("new_kraj")?.Id.ToString(),
            Street = street,
            Number = number,
            Address = $"{street} {number}".Trim(),
            City = city,
            PostalCode = postal,
            AccountType = accountTypeVal?.ToString(),
            AccountTypeId = accountTypeVal,
            Lat = ParseCoordinate(entity.Attributes.TryGetValue("new_latgeo", out var latRaw) ? latRaw : null),
            Lng = ParseCoordinate(entity.Attributes.TryGetValue("new_lnggeo", out var lngRaw) ? lngRaw : null),
            PhotoBase64 = imageBytes != null ? Convert.ToBase64String(imageBytes) : null
        };
    }

    private static double? ParseCoordinate(object raw)
    {
        if (raw is double d) return d;
        if (raw is decimal m) return (double)m;
        return double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) ? value : null;
    }


}
