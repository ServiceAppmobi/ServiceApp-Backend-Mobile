using System.Globalization;
using System.Net;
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
    string GetCountryCode(Guid contactId);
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

    public string GetCountryCode(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var contact = service.Retrieve("contact", contactId, new ColumnSet("new_kraj"));
        var countryRef = contact.GetAttributeValue<EntityReference>("new_kraj");
        if (countryRef == null) return null;

        var country = service.Retrieve("new_panstwo", countryRef.Id, new ColumnSet("new_kodpanstwa"));
        return country.GetAttributeValue<string>("new_kodpanstwa")?.Trim().ToUpperInvariant();
    }

    public UserProfileExtend GetUserData(Guid contactId, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = service.Retrieve("contact", contactId, new ColumnSet(true));
        var profile = MapContact(entity, service);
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
        return entity != null ? MapContact(entity, service) : null;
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
        if (!string.IsNullOrWhiteSpace(profile.Street)) entity["new_ulica"] = GetOrCreateLookupReference(service, "new_adres", profile.Street);
        if (profile.Number != null) entity["address1_line2"] = profile.Number.Trim();
        if (!string.IsNullOrWhiteSpace(profile.City)) entity["new_miejscowosc"] = GetOrCreateLookupReference(service, "new_miejscowosc", profile.City);
        if (!string.IsNullOrWhiteSpace(profile.PostalCode)) entity["new_kodpocztowy"] = GetOrCreateLookupReference(service, "new_kodpocztowy", profile.PostalCode);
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
        var crm = _crmFactory.CreateOrganizationService();
        var customerService = new CustomerService(new StripeClient(stripeKey));

        // A CRM customer ID can outlive its Stripe customer (for example after
        // a customer was deleted in the Stripe dashboard). Reuse it only when
        // Stripe confirms that it still exists.
        if (!string.IsNullOrWhiteSpace(profile.StripeCustomerId))
        {
            try
            {
                var existing = await customerService.GetAsync(profile.StripeCustomerId, cancellationToken: ct);
                if (existing != null && existing.Deleted != true)
                    return existing.Id;
            }
            catch (StripeException ex) when (
                ex.StripeError?.Code == "resource_missing" ||
                ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                // The CRM reference is stale. Replace it below.
            }
        }

        var customer = await customerService.CreateAsync(new CustomerCreateOptions
        {
            Email = profile.Email,
            Name = $"{profile.Name} {profile.LastName}".Trim(),
            Phone = profile.Phone,
            Metadata = new Dictionary<string, string>
            {
                ["serviceapp_contact_id"] = contactId.ToString()
            }
        }, cancellationToken: ct);

        // Persist the replacement so subsequent payment requests use the same
        // Stripe customer rather than creating a new one each time.
        crm.Update(new Entity("contact", contactId)
        {
            ["new_stripecustomerid"] = customer.Id
        });

        return customer.Id;
    }

    private static EntityReference GetOrCreateLookupReference(IOrganizationService service, string entityName, string name)
    {
        var query = new QueryExpression(entityName)
        {
            ColumnSet = new ColumnSet("new_name"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_name", ConditionOperator.Equal, name.Trim()) }
            }
        };

        var existing = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        if (existing != null)
            return new EntityReference(entityName, existing.Id);

        var created = new Entity(entityName) { ["new_name"] = name.Trim() };
        return new EntityReference(entityName, service.Create(created));
    }

    private static string ReadTextOrLookupName(Entity entity, IOrganizationService service, string attributeName)
    {
        if (!entity.Attributes.TryGetValue(attributeName, out var value) || value == null)
            return null;

        if (value is string text)
            return text;

        if (value is not EntityReference reference)
            return null;

        if (!string.IsNullOrWhiteSpace(reference.Name))
            return reference.Name;

        var related = service.Retrieve(reference.LogicalName, reference.Id, new ColumnSet(true));
        return related.GetAttributeValue<string>("new_name")
            ?? related.GetAttributeValue<string>("name")
            ?? related.GetAttributeValue<string>("fullname");
    }

    private static double? ReadNumber(Entity entity, string attributeName)
    {
        if (!entity.Attributes.TryGetValue(attributeName, out var raw) || raw == null) return null;
        if (raw is double d) return d;
        if (raw is decimal m) return (double)m;
        if (raw is int i) return i;
        if (raw is long l) return l;
        var text = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Replace(',', '.');
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value : (double?)null;
    }

    private static UserProfileExtend MapContact(Entity entity, IOrganizationService service)
    {
        var imageBytes = entity.GetAttributeValue<byte[]>("entityimage");
        var firstName = entity.GetAttributeValue<string>("firstname");
        var street = ReadTextOrLookupName(entity, service, "new_ulica");
        var number = entity.GetAttributeValue<string>("address1_line2")
            ?? ReadTextOrLookupName(entity, service, "new_budynek");
        var city = ReadTextOrLookupName(entity, service, "new_miejscowosc");
        var postal = ReadTextOrLookupName(entity, service, "new_kodpocztowy");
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
            Lat = ReadNumber(entity, "new_latgeo"),
            Lng = ReadNumber(entity, "new_lnggeo"),
            StripeCustomerId = entity.GetAttributeValue<string>("new_stripecustomerid"),
            PhotoBase64 = imageBytes != null ? Convert.ToBase64String(imageBytes) : null
        };
    }
}
