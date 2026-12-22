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
    List<EmailMessageModel> GetEmails(Guid contactId);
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
        return new ServiceEnabledResponse { Value = true };
    }

    public List<EmailMessageModel> GetEmails(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();

        // Dynamics email participants are stored in activityparty, not as plain
        // strings on the email activity. First find activities involving this contact.
        var contactParties = new QueryExpression("activityparty")
        {
            ColumnSet = new ColumnSet("activityid"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("partyid", ConditionOperator.Equal, contactId),
                    new ConditionExpression("activityid", ConditionOperator.NotNull)
                }
            },
            TopCount = 500
        };
        var activityIds = service.RetrieveMultiple(contactParties).Entities
            .Select(x => x.GetAttributeValue<EntityReference>("activityid"))
            .Where(x => x != null && x.LogicalName == "email")
            .Select(x => x.Id)
            .Distinct()
            .ToArray();

        if (activityIds.Length == 0)
            return new List<EmailMessageModel>();

        var emails = service.RetrieveMultiple(new QueryExpression("email")
        {
            ColumnSet = new ColumnSet("activityid", "subject", "description", "createdon"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("activityid", ConditionOperator.In, activityIds.Cast<object>().ToArray()) }
            },
            TopCount = 500
        }).Entities;

        var parties = service.RetrieveMultiple(new QueryExpression("activityparty")
        {
            ColumnSet = new ColumnSet("activityid", "addressused", "participationtypemask"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("activityid", ConditionOperator.In, activityIds.Cast<object>().ToArray()) }
            },
            TopCount = 2000
        }).Entities;

        var addresses = parties
            .Select(p => new
            {
                ActivityId = p.GetAttributeValue<EntityReference>("activityid")?.Id,
                Address = p.GetAttributeValue<string>("addressused"),
                Role = p.GetAttributeValue<OptionSetValue>("participationtypemask")?.Value
            })
            .Where(p => p.ActivityId.HasValue && !string.IsNullOrWhiteSpace(p.Address))
            .GroupBy(p => p.ActivityId.Value)
            .ToDictionary(
                g => g.Key,
                g => new
                {
                    From = string.Join("; ", g.Where(p => p.Role == 1).Select(p => p.Address).Distinct()),
                    To = string.Join("; ", g.Where(p => p.Role is 2 or 3 or 4).Select(p => p.Address).Distinct())
                });

        return emails.Select(email =>
        {
            addresses.TryGetValue(email.Id, out var participants);
            return new EmailMessageModel
            {
                createAt = email.GetAttributeValue<DateTime?>("createdon"),
                emailFrom = participants?.From ?? string.Empty,
                emailTo = participants?.To ?? string.Empty,
                topic = email.GetAttributeValue<string>("subject") ?? string.Empty,
                messageBody = email.GetAttributeValue<string>("description") ?? string.Empty
            };
        })
        .OrderByDescending(x => x.createAt)
        .ToList();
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
            Name = $"{profile.Name} {profile.LastName}".Trim(),
            Phone = profile.Phone
        }, cancellationToken: ct);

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
            Lat = entity.GetAttributeValue<double?>("new_latgeo"),
            Lng = entity.GetAttributeValue<double?>("new_lnggeo"),
            PhotoBase64 = imageBytes != null ? Convert.ToBase64String(imageBytes) : null
        };
    }
}
