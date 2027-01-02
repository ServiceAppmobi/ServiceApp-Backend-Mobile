using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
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

        // Legacy parity: provider company profile and offered services
        // (new_swiadczona_usuga -> subject, with topic translations). The
        // Promote My Service wizard step 1 lists these providedServices.
        var account = FindAccountByPrimaryContact(service, contactId);
        if (account != null)
        {
            profile.CompanyName = account.GetAttributeValue<string>("name");
            profile.Nip = account.GetAttributeValue<string>("new_nip");
            profile.CompanyDescription = account.GetAttributeValue<string>("description");

            var areaValue = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
            if (areaValue.HasValue)
            {
                profile.CompanyBusinessAreaId = areaValue.Value.ToString();
                profile.CompanyBusinessArea = GetOptionLabel(service, "account", "new_obszardzialalnosci", areaValue.Value);
            }

            var priceListRef = account.GetAttributeValue<EntityReference>("new_cennik");
            if (priceListRef != null)
            {
                try
                {
                    profile.PriceList = service.Retrieve("pricelevel", priceListRef.Id, new ColumnSet("name"))
                        .GetAttributeValue<string>("name");
                }
                catch { /* price list is optional display data */ }
            }

            profile.ProvidedServices = GetProvidedServices(service, account.Id, culture);
        }
        return profile;
    }

    private static Entity FindAccountByPrimaryContact(IOrganizationService service, Guid contactId)
    {
        var query = new QueryExpression("account")
        {
            ColumnSet = new ColumnSet("name", "new_nip", "description", "new_obszardzialalnosci", "new_cennik"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("primarycontactid", ConditionOperator.Equal, contactId) }
            }
        };
        return service.RetrieveMultiple(query).Entities.FirstOrDefault();
    }

    private static string GetOptionLabel(IOrganizationService service, string entityName, string attributeName, int value)
    {
        try
        {
            var request = new RetrieveAttributeRequest
            {
                EntityLogicalName = entityName,
                LogicalName = attributeName,
                RetrieveAsIfPublished = true
            };
            var response = (RetrieveAttributeResponse)service.Execute(request);
            var optionSet = ((EnumAttributeMetadata)response.AttributeMetadata).OptionSet;
            return optionSet?.Options
                .FirstOrDefault(o => o.Value == value)
                ?.Label?.LocalizedLabels?.FirstOrDefault()?.Label;
        }
        catch
        {
            return null;
        }
    }

    private static List<ProvidedServiceModel> GetProvidedServices(IOrganizationService service, Guid accountId, CultureInfo culture)
    {
        var links = service.RetrieveMultiple(new QueryExpression("new_swiadczona_usuga")
        {
            ColumnSet = new ColumnSet("new_swiadczona_usluga"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_klient", ConditionOperator.Equal, accountId) }
            },
            TopCount = 1000
        }).Entities;

        var serviceIds = links
            .Select(x => x.GetAttributeValue<EntityReference>("new_swiadczona_usluga")?.Id)
            .Where(id => id.HasValue)
            .Select(id => id.Value)
            .Distinct()
            .ToList();
        if (serviceIds.Count == 0) return new List<ProvidedServiceModel>();

        var subjects = service.RetrieveMultiple(new QueryExpression("subject")
        {
            ColumnSet = new ColumnSet("subjectid", "title"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("subjectid", ConditionOperator.In,
                        serviceIds.Cast<object>().ToArray())
                }
            }
        }).Entities;

        var titles = subjects.ToDictionary(s => s.Id, s => s.GetAttributeValue<string>("title") ?? string.Empty);
        var translations = DictionariesRepository.GetSubjectTranslations(
            service, DictionariesRepository.GetLanguageOptionValue(culture));

        return serviceIds
            .Where(titles.ContainsKey)
            .Select(id => new ProvidedServiceModel
            {
                serviceId = id.ToString(),
                name = translations.TryGetValue(id, out var translated) && !string.IsNullOrWhiteSpace(translated)
                    ? translated
                    : titles[id]
            })
            .OrderBy(x => x.name)
            .ToList();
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
        if (!string.IsNullOrWhiteSpace(profile.StripeCustomerId))
        {
            return profile.StripeCustomerId;
        }

        var client = new StripeClient(stripeKey);
        var customerService = new CustomerService(client);
        var contactKey = contactId.ToString("D");

        // AspNetUserDetails has no verified StripeCustomerId schema in every
        // deployment. Keep the CRM contact association in Stripe metadata so
        // retries and later requests resolve the same customer without relying
        // on an unverified SQL column.
        var existing = await customerService.SearchAsync(new CustomerSearchOptions
        {
            Query = $"metadata['serviceapp_contact_id']:'{contactKey}'",
            Limit = 1
        }, cancellationToken: ct);
        var match = existing?.Data?.FirstOrDefault();
        if (match != null)
            return match.Id;

        var customer = await customerService.CreateAsync(new CustomerCreateOptions
        {
            Email = profile.Email,
            Name = $"{profile.Name} {profile.LastName}".Trim(),
            Phone = profile.Phone,
            Metadata = new Dictionary<string, string>
            {
                ["serviceapp_contact_id"] = contactKey,
                ["service"] = "ServiceApp Mobile"
            }
        }, new RequestOptions
        {
            IdempotencyKey = $"serviceapp-mobile-customer-{contactKey}"
        }, cancellationToken: ct);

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
            PhotoBase64 = imageBytes != null ? Convert.ToBase64String(imageBytes) : null
        };
    }
}
