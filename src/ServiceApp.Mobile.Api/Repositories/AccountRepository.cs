using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Areas.api.Consts;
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
    BaseOperationResult SendPasswordResetSms(Guid contactId, string login, string email, string newPassword, CultureInfo culture);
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
        var profile = MapContact(service, entity);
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
        return entity != null ? MapContact(service, entity) : null;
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
        var service = _crmFactory.CreateOrganizationService();
        var contact = service.Retrieve("contact", contactId, new ColumnSet("new_orderacceptingfee", "new_kraj"));
        var response = new ServiceEnabledResponse
        {
            Value = contact.GetAttributeValue<bool?>("new_orderacceptingfee") == true
        };

        var countryRef = contact.GetAttributeValue<EntityReference>("new_kraj");
        if (countryRef == null)
            return response;

        var stripeKey = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(stripeKey) || stripeKey.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            return response;

        var country = service.Retrieve("new_panstwo", countryRef.Id, new ColumnSet("new_name"));
        var countryName = country.GetAttributeValue<string>("new_name");
        if (string.IsNullOrWhiteSpace(countryName))
            return response;

        var stripe = new StripeClient(stripeKey);
        var products = new ProductService(stripe).List(new ProductListOptions { Limit = 50 });
        var product = products.Data.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.Name) && p.Name.Length >= 3 &&
            p.Name.Substring(0, 3) == "ASR" &&
            string.Equals(p.UnitLabel, countryName, StringComparison.OrdinalIgnoreCase));
        if (product == null)
            return response;

        var prices = new PriceService(stripe).List(new PriceListOptions
        {
            Product = product.Id,
            Active = true,
            Limit = 20
        });
        var price = prices.Data.OrderByDescending(p => p.Created).FirstOrDefault();
        if (price?.UnitAmountDecimal == null)
            return response;

        var currency = price.Currency?.ToUpperInvariant();
        response.Currency = CurrencySymbol(currency);
        var amount = price.UnitAmountDecimal.Value;
        response.Price = ZeroDecimalCurrencies.Contains(currency ?? string.Empty)
            ? amount.ToString(CultureInfo.InvariantCulture)
            : (amount / 100m).ToString(CultureInfo.InvariantCulture);
        return response;
    }

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF",
        "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    private static string CurrencySymbol(string currencyCode)
    {
        if (string.IsNullOrWhiteSpace(currencyCode)) return null;
        return CultureInfo.GetCultures(CultureTypes.SpecificCultures)
            .Select(c => { try { return new RegionInfo(c.Name); } catch { return null; } })
            .Where(r => r != null && string.Equals(r.ISOCurrencySymbol, currencyCode, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.CurrencySymbol)
            .FirstOrDefault();
    }

    public BaseOperationResult SendPasswordResetSms(Guid contactId, string login, string email, string newPassword, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        Entity contact;
        try
        {
            contact = service.Retrieve("contact", contactId,
                new ColumnSet("middlename", "emailaddress1", "mobilephone"));
        }
        catch
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E272,
                Message = "The account contact could not be verified."
            });
        }

        var storedEmail = contact.GetAttributeValue<string>("emailaddress1");
        var storedLogin = contact.GetAttributeValue<string>("middlename");
        if (!string.Equals(storedEmail, email, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(storedLogin, login, StringComparison.Ordinal))
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E272,
                Message = "The account contact could not be verified."
            });

        var phone = contact.GetAttributeValue<string>("mobilephone");
        if (string.IsNullOrWhiteSpace(phone))
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E077,
                Message = "There is no mobile phone number on this account."
            });

        var sms = new Entity("posms_smsmessage")
        {
            ["posms_phonenumber"] = phone,
            ["regardingobjectid"] = new EntityReference("contact", contactId),
            ["subject"] = FormatPasswordResetSms(culture, newPassword)
        };
        var smsId = service.Create(sms);
        service.Update(new Entity("posms_smsmessage", smsId)
        {
            ["statecode"] = new OptionSetValue(1) // Completed, as in the legacy WebService
        });

        return new BaseOperationResult(true);
    }

    private static string FormatPasswordResetSms(CultureInfo culture, string password)
    {
        var template = culture?.TwoLetterISOLanguageName?.ToLowerInvariant() switch
        {
            "pl" => "Nowe hasło do konta w systemie ServiceApp to: {0}. Powyższe hasło mogą Państwo zmienić w ustawieniach konta po zalogowaniu się do serwisu.",
            "es" => "ServiceApp: La nueva contraseña para su cuenta es: {0}. Esta contraseña se puede cambiar después de iniciar sesión en su cuenta en el sitio web.",
            "fr" => "ServiceApp : le nouveau mot de passe de votre compte est : {0}. Vous pourrez le modifier après vous être connecté.",
            _ => "New password to your ServiceApp account is: {0}. This password can be changed after login."
        };
        return string.Format(CultureInfo.InvariantCulture, template, password);
    }

    public List<EmailMessageModel> GetEmails(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var contact = service.Retrieve("contact", contactId, new ColumnSet("emailaddress1"));
        var contactEmail = contact.GetAttributeValue<string>("emailaddress1")?.Trim();
        // Legacy GetEmails returns messages addressed to the contact e-mail
        // or messages regarding the contact. activityparty also catches
        // recipient rows linked directly to the contact.
        var toParties = service.RetrieveMultiple(new QueryExpression("activityparty")
        {
            ColumnSet = new ColumnSet("activityid"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("partyid", ConditionOperator.Equal, contactId),
                    new ConditionExpression("participationtypemask", ConditionOperator.Equal, 2),
                    new ConditionExpression("activityid", ConditionOperator.NotNull)
                }
            },
            TopCount = 500
        }).Entities;
        var toEmailIds = toParties
            .Select(x => x.GetAttributeValue<EntityReference>("activityid"))
            .Where(x => x != null && x.LogicalName == "email")
            .Select(x => x.Id)
            .Distinct()
            .ToArray();

        var emailFilter = new FilterExpression(LogicalOperator.Or)
        {
            Conditions = { new ConditionExpression("regardingobjectid", ConditionOperator.Equal, contactId) }
        };
        if (!string.IsNullOrWhiteSpace(contactEmail))
            emailFilter.AddCondition("torecipients", ConditionOperator.Like, $"%{contactEmail}%");
        if (toEmailIds.Length > 0)
            emailFilter.AddCondition("activityid", ConditionOperator.In, toEmailIds.Cast<object>().ToArray());

        var query = new QueryExpression("email")
        {
            ColumnSet = new ColumnSet("activityid", "createdon", "subject", "description"),
            Criteria = emailFilter,
            TopCount = 500
        };
        query.AddOrder("createdon", OrderType.Descending);
        var emails = service.RetrieveMultiple(query).Entities;
        if (emails.Count == 0)
            return new List<EmailMessageModel>();

        var emailIds = emails.Select(x => x.Id).Distinct().ToArray();
        var parties = service.RetrieveMultiple(new QueryExpression("activityparty")
        {
            ColumnSet = new ColumnSet("activityid", "addressused", "participationtypemask"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("activityid", ConditionOperator.In, emailIds.Cast<object>().ToArray()) }
            },
            TopCount = 2000
        }).Entities;

        var partyAddresses = parties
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
                    From = string.Join(";", g.Where(p => p.Role == 1).Select(p => p.Address).Distinct()),
                    To = string.Join(";", g.Where(p => p.Role == 2).Select(p => p.Address).Distinct())
                });

        static string ReadPartyText(Entity email, string attribute, string fallback)
        {
            if (email.Attributes.TryGetValue(attribute, out var value))
            {
                if (value is string text && !string.IsNullOrWhiteSpace(text))
                    return text;
                if (value is EntityCollection collection)
                {
                    var values = collection.Entities
                        .Select(p => p.GetAttributeValue<string>("addressused"))
                        .Where(x => !string.IsNullOrWhiteSpace(x));
                    var joined = string.Join(";", values);
                    if (!string.IsNullOrWhiteSpace(joined)) return joined;
                }
            }
            return fallback ?? string.Empty;
        }

        return emails.Select(email =>
        {
            partyAddresses.TryGetValue(email.Id, out var addresses);
            return new EmailMessageModel
            {
                createAt = email.GetAttributeValue<DateTime?>("createdon"),
                emailFrom = ReadPartyText(email, "sender", addresses?.From),
                emailTo = ReadPartyText(email, "torecipients", addresses?.To),
                topic = email.GetAttributeValue<string>("subject") ?? string.Empty,
                messageBody = email.GetAttributeValue<string>("description") ?? string.Empty
            };
        }).ToList();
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

    private static UserProfileExtend MapContact(IOrganizationService service, Entity entity)
    {
        var imageBytes = entity.GetAttributeValue<byte[]>("entityimage");
        var firstName = entity.GetAttributeValue<string>("firstname");
        var streetRef = entity.GetAttributeValue<EntityReference>("new_ulica");
        var cityRef = entity.GetAttributeValue<EntityReference>("new_miejscowosc");
        var postalRef = entity.GetAttributeValue<EntityReference>("new_kodpocztowy");
        var countryRef = entity.GetAttributeValue<EntityReference>("new_kraj");
        var accountTypeVal = entity.GetAttributeValue<OptionSetValue>("new_stanowisko")?.Value ?? (int)AccountType.AppUser;
        var latitude = CrmValueHelpers.ParseCoordinate(entity.GetAttributeValue<string>("new_latgeo"));
        var longitude = CrmValueHelpers.ParseCoordinate(entity.GetAttributeValue<string>("new_lnggeo"));

        Entity account = null;
        if (accountTypeVal == (int)AccountType.ServiceProvider)
        {
            var accountId = CrmValueHelpers.ResolveProviderAccountId(service, entity.Id);
            if (accountId.HasValue)
                account = service.Retrieve("account", accountId.Value,
                    new ColumnSet("name", "description", "new_nip", "new_obszardzialalnosci",
                        "new_ulica", "new_numerbudynku", "new_miejscowosc", "new_kodpocztowy",
                        "new_pastwo", "new_cennik"));
        }

        var companyStreet = account?.GetAttributeValue<EntityReference>("new_ulica")?.Name ?? streetRef?.Name;
        var companyNumber = account?.GetAttributeValue<EntityReference>("new_numerbudynku")?.Name
            ?? entity.GetAttributeValue<string>("new_budynek");
        var companyCity = account?.GetAttributeValue<EntityReference>("new_miejscowosc")?.Name ?? cityRef?.Name;
        var companyPostal = account?.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Name ?? postalRef?.Name;
        var companyCountry = account?.GetAttributeValue<EntityReference>("new_pastwo")?.Name ?? countryRef?.Name;
        var areaValue = account?.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value ?? 0;
        var areaLabel = GetOptionLabel(service, "account", "new_obszardzialalnosci", areaValue);

        var providedServices = new List<ProvidedServiceModel>();
        if (account != null)
        {
            var links = service.RetrieveMultiple(new QueryExpression("new_swiadczona_usuga")
            {
                ColumnSet = new ColumnSet("new_swiadczona_usluga"),
                Criteria = new FilterExpression
                {
                    Conditions = { new ConditionExpression("new_klient", ConditionOperator.Equal, account.Id) }
                },
                TopCount = 1000
            }).Entities;
            providedServices = links.Select(x => x.GetAttributeValue<EntityReference>("new_swiadczona_usluga"))
                .Where(x => x != null)
                .Select(x => new ProvidedServiceModel { serviceId = x.Id.ToString(), name = x.Name })
                .ToList();
        }

        var priceListRef = account?.GetAttributeValue<EntityReference>("new_cennik");
        var priceList = priceListRef == null ? null :
            service.Retrieve("pricelevel", priceListRef.Id, new ColumnSet("name")).GetAttributeValue<string>("name");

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
            CountryId = countryRef?.Id.ToString(),
            Country = companyCountry,
            Street = companyStreet,
            Number = companyNumber,
            Address = $"{companyStreet} {companyNumber}".Trim(),
            City = companyCity,
            PostalCode = companyPostal,
            AccountType = accountTypeVal,
            AccountTypeId = accountTypeVal,
            AccountName = account?.GetAttributeValue<string>("name"),
            CompanyName = account?.GetAttributeValue<string>("name"),
            Nip = account?.GetAttributeValue<string>("new_nip"),
            CompanyDescription = account?.GetAttributeValue<string>("description"),
            CompanyBusinessAreaId = areaValue,
            CompanyBusinessArea = areaLabel,
            ProvidedServices = providedServices,
            PriceList = priceList,
            OrderAcceptingFee = entity.GetAttributeValue<bool?>("new_oplatazaprzyjeciezlecenia") == true,
            Lat = latitude,
            Lng = longitude,
            Image = imageBytes != null ? Convert.ToBase64String(imageBytes) : null,
            PhotoBase64 = imageBytes != null ? Convert.ToBase64String(imageBytes) : null
        };
    }

    private static string GetOptionLabel(IOrganizationService service, string entityName, string attributeName, int value)
    {
        var metadata = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
        {
            EntityLogicalName = entityName,
            LogicalName = attributeName,
            RetrieveAsIfPublished = true
        });
        return ((EnumAttributeMetadata)metadata.AttributeMetadata).OptionSet.Options
            .FirstOrDefault(o => o.Value == value)?.Label?.UserLocalizedLabel?.Label;
    }}
