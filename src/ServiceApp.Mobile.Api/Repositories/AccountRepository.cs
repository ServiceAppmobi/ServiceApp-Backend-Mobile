using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Infrastructure.Crm;
using Stripe;
using AccountType = RoyalApps.Areas.api.Models.AccountModel.AccountType;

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
    ServiceAreaResponse GetServiceArea(Guid contactId);
    BaseOperationResult UpdateServiceArea(Guid contactId, ServiceAreaUpdateRequest request);
    List<EmailMessageModel> GetEmails(Guid contactId);
    List<ApartmentInfo> GetUserApartmentsList(Guid contactId);
    HomeScreenModel GetHomeScreenData(Guid contactId, Guid apartmentId);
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
        var profile = MapContact(service, entity, culture);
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
        return entity != null ? MapContact(service, entity, CultureInfo.CurrentCulture) : null;
    }

    public BaseOperationResult UpdateUserData(Guid contactId, UserProfileExtend profile, CultureInfo culture)
    {
        if (profile == null) return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E502 });
        var service = _crmFactory.CreateOrganizationService();

        var current = service.Retrieve("contact", contactId,
            new ColumnSet("new_stanowisko", "new_kraj", "new_latgeo", "new_lnggeo"));
        var currentType = current.GetAttributeValue<OptionSetValue>("new_stanowisko")?.Value ?? (int)AccountType.AppUser;
        var accountType = profile.AccountType == 0 ? currentType : profile.AccountType;
        if (accountType == (int)AccountType.AppUser && currentType == (int)AccountType.ServiceProvider)
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E268,
                Message = _configuration["Errors:E268"] ?? "A service provider account cannot be changed to a customer account."
            });

        var countryId = Guid.TryParse(profile.CountryId, out var parsedCountryId)
            ? parsedCountryId : current.GetAttributeValue<EntityReference>("new_kraj")?.Id ?? Guid.Empty;
        if (countryId == Guid.Empty)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E083 });

        var country = service.Retrieve("new_panstwo", countryId, new ColumnSet("new_cennik"));
        var postalId = CreateOrGetLookup(service, "new_kodpocztowy", profile.PostalCode);
        var cityId = CreateOrGetLookup(service, "new_miejscowosc", profile.City);
        var streetId = CreateOrGetLookup(service, "new_adres", profile.Street);
        if (!postalId.HasValue || !cityId.HasValue || !streetId.HasValue)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E502 });

        var contactUpdate = new Entity("contact", contactId)
        {
            ["firstname"] = profile.Name ?? profile.FirstName ?? string.Empty,
            ["lastname"] = profile.LastName ?? string.Empty,
            ["emailaddress1"] = profile.Email ?? string.Empty,
            ["telephone1"] = profile.Phone ?? string.Empty,
            ["mobilephone"] = profile.Phone ?? string.Empty,
            ["new_budynek"] = profile.Number ?? string.Empty,
            ["new_miejscowosc"] = new EntityReference("new_miejscowosc", cityId.Value),
            ["new_kraj"] = new EntityReference("new_panstwo", countryId),
            ["new_kodpocztowy"] = new EntityReference("new_kodpocztowy", postalId.Value),
            ["new_ulica"] = new EntityReference("new_adres", streetId.Value),
            ["new_stanowisko"] = new OptionSetValue(accountType)
        };
        if (profile.Lat.HasValue) contactUpdate["new_latgeo"] = profile.Lat.Value.ToString(CultureInfo.InvariantCulture);
        if (profile.Lng.HasValue) contactUpdate["new_lnggeo"] = profile.Lng.Value.ToString(CultureInfo.InvariantCulture);
        service.Update(contactUpdate);

        if (accountType != (int)AccountType.ServiceProvider)
            return new BaseOperationResult(true);

        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        Entity account = accountId.HasValue
            ? service.Retrieve("account", accountId.Value, new ColumnSet("new_cennik", "primarycontactid"))
            : new Entity("account");
        var numberId = CreateOrGetLookup(service, "new_numerbloku", profile.Number);
        if (!numberId.HasValue)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E502 });

        var area = profile.CompanyBusinessAreaId;
        if (area <= 0)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E114 });

        account["name"] = profile.CompanyName ?? $"{profile.Name ?? profile.FirstName} {profile.LastName}".Trim();
        account["new_nip"] = profile.Nip ?? string.Empty;
        account["description"] = profile.CompanyDescription ?? string.Empty;
        account["new_obszardzialalnosci"] = new OptionSetValue(area);
        account["emailaddress1"] = profile.Email ?? string.Empty;
        account["new_telefonkomrkowy"] = profile.Phone ?? string.Empty;
        account["primarycontactid"] = new EntityReference("contact", contactId);
        account["new_ulica"] = new EntityReference("new_adres", streetId.Value);
        account["new_miejscowo"] = new EntityReference("new_miejscowosc", cityId.Value);
        account["new_numerbudynku"] = new EntityReference("new_numerbloku", numberId.Value);
        account["new_kodpocztowy"] = new EntityReference("new_kodpocztowy", postalId.Value);
        account["new_pastwo"] = new EntityReference("new_panstwo", countryId);
        account["businesstypecode"] = new OptionSetValue(100000001);
        if (account.GetAttributeValue<EntityReference>("new_cennik") == null)
        {
            var priceList = country.GetAttributeValue<EntityReference>("new_cennik");
            if (priceList != null) account["new_cennik"] = priceList;
        }
        if (account.Id == Guid.Empty)
        {
            account["new_produkt"] = new EntityReference("product", Guid.Parse("16E0FAD5-357B-E511-80F0-3863BB358FA8"));
            account["new_jednostkabiznesowa"] = new EntityReference("businessunit", Guid.Parse("D4CBD43D-E24D-E111-91F8-1CC1DE6D1BD7"));
            account["new_ty"] = new OptionSetValue(100000003);
            account["new_statuskonta"] = new OptionSetValue(100000004);
            account["new_typkonta"] = new OptionSetValue(100000000);
            service.Create(account);
        }
        else
        {
            service.Update(account);
        }

        var savedAccountId = account.Id;
        if (savedAccountId == Guid.Empty)
            savedAccountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId) ?? Guid.Empty;
        if (savedAccountId == Guid.Empty)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E214 });

        var existingLinks = service.RetrieveMultiple(new QueryExpression("new_swiadczona_usuga")
        {
            ColumnSet = new ColumnSet("new_swiadczona_usluga"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_klient", ConditionOperator.Equal, savedAccountId) }
            },
            TopCount = 1000
        }).Entities;
        var requestedServices = (profile.ProvidedServices ?? new List<ProvidedServiceModel>())
            .Select(x => Guid.TryParse(x?.serviceId, out var id) ? id : Guid.Empty)
            .Where(x => x != Guid.Empty).Distinct().ToHashSet();
        foreach (var link in existingLinks)
        {
            var serviceRef = link.GetAttributeValue<EntityReference>("new_swiadczona_usluga");
            if (serviceRef != null && !requestedServices.Contains(serviceRef.Id))
                service.Delete("new_swiadczona_usuga", link.Id);
        }
        foreach (var serviceId in requestedServices)
        {
            if (existingLinks.Any(x => x.GetAttributeValue<EntityReference>("new_swiadczona_usluga")?.Id == serviceId))
                continue;
            service.Retrieve("subject", serviceId, new ColumnSet("subjectid"));
            service.Create(new Entity("new_swiadczona_usuga")
            {
                ["new_klient"] = new EntityReference("account", savedAccountId),
                ["new_swiadczona_usluga"] = new EntityReference("subject", serviceId)
            });
        }
        return new BaseOperationResult(true);
    }

    private static Guid? CreateOrGetLookup(IOrganizationService service, string entityName, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var existing = service.RetrieveMultiple(new QueryExpression(entityName)
        {
            ColumnSet = new ColumnSet("new_name"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_name", ConditionOperator.Equal, value.Trim()) }
            }
        }).Entities.FirstOrDefault();
        return existing?.Id ?? service.Create(new Entity(entityName) { ["new_name"] = value.Trim() });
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

    public ServiceAreaResponse GetServiceArea(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return new ServiceAreaResponse();

        var account = service.Retrieve("account", accountId.Value, new ColumnSet("new_obszardzialalnosci"));
        var selectedValue = account.GetAttributeValue<OptionSetValue>("new_obszardzialalnosci")?.Value;
        var options = GetServiceAreaOptions(service).Options;
        var selected = options.FirstOrDefault(x => x.Value == selectedValue);
        var label = selected?.Label?.UserLocalizedLabel?.Label ??
            selected?.Label?.LocalizedLabels?.FirstOrDefault()?.Label;
        var distance = ParseServiceAreaRadius(label);

        return new ServiceAreaResponse
        {
            companyBusinessAreaId = selectedValue,
            distance = distance,
            radiusKm = distance,
            label = label
        };
    }

    public BaseOperationResult UpdateServiceArea(Guid contactId, ServiceAreaUpdateRequest request)
    {
        if (request == null)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E502, Message = "Service area request is required." });

        var service = _crmFactory.CreateOrganizationService();
        var accountId = CrmValueHelpers.ResolveProviderAccountId(service, contactId);
        if (!accountId.HasValue)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E501, Message = "Provider account was not found." });

        var options = GetServiceAreaOptions(service);
        var selected = request.companyBusinessAreaId.HasValue
            ? options.Options.FirstOrDefault(x => x.Value == (int)request.companyBusinessAreaId.Value)
            : null;

        var requestedRadius = request.distance ?? request.radiusKm;
        if (selected == null && requestedRadius.HasValue &&
            double.IsFinite(requestedRadius.Value) && requestedRadius.Value > 0 && requestedRadius.Value <= 1000)
        {
            selected = options.Options
                .Select(x => new { Option = x, Radius = ParseServiceAreaRadius(x.Label?.UserLocalizedLabel?.Label ?? x.Label?.LocalizedLabels?.FirstOrDefault()?.Label) })
                .Where(x => x.Radius.HasValue)
                .OrderBy(x => Math.Abs(x.Radius.Value - requestedRadius.Value))
                .Select(x => x.Option)
                .FirstOrDefault();
        }

        if (selected?.Value == null)
            return new BaseOperationResult(false, new ErrorMessage { Code = CommonConsts.E502, Message = "Requested service area is not configured in CRM." });

        service.Update(new Entity("account", accountId.Value)
        {
            ["new_obszardzialalnosci"] = new OptionSetValue(selected.Value.Value)
        });
        return new BaseOperationResult(true);
    }

    private static OptionSetMetadata GetServiceAreaOptions(IOrganizationService service)
    {
        var response = (RetrieveAttributeResponse)service.Execute(new RetrieveAttributeRequest
        {
            EntityLogicalName = "account",
            LogicalName = "new_obszardzialalnosci",
            RetrieveAsIfPublished = true
        });
        return ((EnumAttributeMetadata)response.AttributeMetadata).OptionSet;
    }

    private static double? ParseServiceAreaRadius(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return null;
        var match = Regex.Match(label, @"([0-9]+(?:[.,][0-9]+)?)");
        if (!match.Success)
            return null;
        var value = match.Groups[1].Value.Replace(',', '.');
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var radius)
            ? radius : null;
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

        var stripeKey = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"] ?? _configuration["StripeSecretKey"];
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
        if (string.IsNullOrWhiteSpace(contactEmail))
            return new List<EmailMessageModel>();

        static List<Entity> RetrieveAll(IOrganizationService organizationService, QueryExpression query)
        {
            var results = new List<Entity>();
            query.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
            while (true)
            {
                var page = organizationService.RetrieveMultiple(query);
                results.AddRange(page.Entities);
                if (!page.MoreRecords)
                    break;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
            return results;
        }

        // Match the legacy contract without applying a LIKE condition to the
        // CRM party-list column. Recipient addresses live in activityparty.
        var emailColumns = new ColumnSet("activityid", "createdon", "subject", "description", "sender", "torecipients");
        var regardingQuery = new QueryExpression("email")
        {
            ColumnSet = emailColumns,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("regardingobjectid", ConditionOperator.Equal, contactId) }
            }
        };
        regardingQuery.AddOrder("createdon", OrderType.Descending);

        var recipientQuery = new QueryExpression("email")
        {
            ColumnSet = emailColumns,
            Distinct = true
        };
        var recipientParty = recipientQuery.AddLink("activityparty", "activityid", "activityid", JoinOperator.Inner);
        recipientParty.LinkCriteria.AddCondition("participationtypemask", ConditionOperator.Equal, 2);
        recipientParty.LinkCriteria.AddCondition("addressused", ConditionOperator.Equal, contactEmail);
        recipientQuery.AddOrder("createdon", OrderType.Descending);

        var emails = RetrieveAll(service, regardingQuery)
            .Concat(RetrieveAll(service, recipientQuery))
            .GroupBy(email => email.Id)
            .Select(group => group.First())
            .OrderByDescending(email => email.GetAttributeValue<DateTime?>("createdon"))
            .ToList();
        if (emails.Count == 0)
            return new List<EmailMessageModel>();

        var partyAddresses = new Dictionary<Guid, (string From, string To)>();
        foreach (var emailIdBatch in emails.Select(x => x.Id).Distinct().Chunk(500))
        {
            var parties = RetrieveAll(service, new QueryExpression("activityparty")
            {
                ColumnSet = new ColumnSet("activityid", "addressused", "participationtypemask"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("activityid", ConditionOperator.In, emailIdBatch.Cast<object>().ToArray())
                    }
                }
            });

            foreach (var group in parties
                .Select(p => new
                {
                    ActivityId = p.GetAttributeValue<EntityReference>("activityid")?.Id,
                    Address = p.GetAttributeValue<string>("addressused"),
                    Role = p.GetAttributeValue<OptionSetValue>("participationtypemask")?.Value
                })
                .Where(p => p.ActivityId.HasValue && !string.IsNullOrWhiteSpace(p.Address))
                .GroupBy(p => p.ActivityId!.Value))
            {
                partyAddresses[group.Key] = (
                    string.Join(";", group.Where(p => p.Role == 1).Select(p => p.Address).Distinct()),
                    string.Join(";", group.Where(p => p.Role == 2).Select(p => p.Address).Distinct()));
            }
        }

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
                    if (!string.IsNullOrWhiteSpace(joined))
                        return joined;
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
                emailFrom = ReadPartyText(email, "sender", addresses.From),
                emailTo = ReadPartyText(email, "torecipients", addresses.To),
                topic = email.GetAttributeValue<string>("subject") ?? string.Empty,
                messageBody = email.GetAttributeValue<string>("description") ?? string.Empty
            };
        }).ToList();
    }


    public List<ApartmentInfo> GetUserApartmentsList(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_lokal")
        {
            ColumnSet = new ColumnSet("new_name", "new_najemca1", "new_wasciciel", "new_wlasciciel2", "new_wasciciel3"),
            Criteria = new FilterExpression(LogicalOperator.Or)
            {
                Conditions =
                {
                    new ConditionExpression("new_najemca1", ConditionOperator.Equal, contactId),
                    new ConditionExpression("new_wasciciel", ConditionOperator.Equal, contactId),
                    new ConditionExpression("new_wlasciciel2", ConditionOperator.Equal, contactId),
                    new ConditionExpression("new_wasciciel3", ConditionOperator.Equal, contactId)
                }
            }
        };
        query.AddOrder("new_name", OrderType.Ascending);
        return service.RetrieveMultiple(query).Entities.Select(apartment =>
        {
            var tenant = apartment.GetAttributeValue<EntityReference>("new_najemca1");
            var role = tenant?.Id == contactId ? "Tenant" : "Owner";
            return new ApartmentInfo
            {
                Id = apartment.Id.ToString(),
                Name = apartment.GetAttributeValue<string>("new_name"),
                Role = role
            };
        }).ToList();
    }

    public HomeScreenModel GetHomeScreenData(Guid contactId, Guid apartmentId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var apartment = service.RetrieveMultiple(new QueryExpression("new_lokal")
        {
            ColumnSet = new ColumnSet("new_name", "new_saldo", "new_sumalaczna", "new_terminplatnosci",
                "new_najemca1", "new_wasciciel", "new_wasciciel2", "new_wasciciel3",
                "new_ulica", "new_kodpocztowy", "new_pastwo", "new_wspolnota"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_lokalid", ConditionOperator.Equal, apartmentId) }
            },
            TopCount = 1
        }).Entities.FirstOrDefault();
        if (apartment == null) return null;
        var relatedContactIds = new[]
        {
            apartment.GetAttributeValue<EntityReference>("new_najemca1")?.Id,
            apartment.GetAttributeValue<EntityReference>("new_wasciciel")?.Id,
            apartment.GetAttributeValue<EntityReference>("new_wasciciel2")?.Id,
            apartment.GetAttributeValue<EntityReference>("new_wasciciel3")?.Id
        };
        if (!relatedContactIds.Contains(contactId))
            throw new UnauthorizedAccessException("The apartment does not belong to the authenticated user.");

        var countryRef = apartment.GetAttributeValue<EntityReference>("new_pastwo");
        var currency = _configuration["AppSettings:Currency"] ?? _configuration["Currency"] ?? "EUR";
        if (countryRef != null)
        {
            try
            {
                var country = service.Retrieve("new_panstwo", countryRef.Id, new ColumnSet("new_kodpanstwa"));
                var code = country.GetAttributeValue<string>("new_kodpanstwa");
                currency = code?.ToUpperInvariant() switch
                {
                    "BR" or "BRA" => "BRL", "MX" or "MEX" => "MXN",
                    "PL" or "POL" => "PLN", "IE" or "IRL" => "EUR",
                    "ES" or "ESP" => "EUR", "GB" or "GBR" => "GBP",
                    "US" or "USA" => "USD", _ => currency
                };
            }
            catch { }
        }
        var balance = apartment.GetAttributeValue<decimal?>("new_saldo") ?? 0m;
        var rent = apartment.GetAttributeValue<decimal?>("new_sumalaczna") ?? 0m;
        var paymentDay = apartment.GetAttributeValue<OptionSetValue>("new_terminplatnosci")?.Value ?? -1;
        var day = paymentDay switch
        {
            100000000 => 2, 100000001 => 5, 100000002 => 7, 100000003 => 10,
            100000004 => 14, 100000005 => 21, 100000006 => 25, 100000007 => 30, _ => 0
        };
        var now = DateTime.Now;
        var due = day == 30 ? new DateTime(now.Year, now.Month, 1).AddMonths(1)
            : new DateTime(now.Year, now.Month, 1).AddDays(day);
        if (due < now) due = due.AddMonths(1);

        var payments = service.RetrieveMultiple(new QueryExpression("new_wplatyzaliczkiczynszowej")
        {
            ColumnSet = new ColumnSet("createdon", "new_kwotawplaty"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_kontakt", ConditionOperator.Equal, contactId),
                    new ConditionExpression("new_lokal", ConditionOperator.Equal, apartmentId)
                }
            },
            Orders = { new OrderExpression("createdon", OrderType.Descending) },
            TopCount = 100
        }).Entities.Select(payment => new ApartmentPayment
        {
            Date = payment.GetAttributeValue<DateTime?>("createdon")?.Date.ToString() ?? string.Empty,
            Amount = $"{(payment.GetAttributeValue<decimal?>("new_kwotawplaty") ?? 0m):N2} {currency}"
        }).ToList();

        string meetingDate = null;
        var community = apartment.GetAttributeValue<EntityReference>("new_wspolnota");
        if (community != null)
        {
            var appointments = service.RetrieveMultiple(new QueryExpression("appointment")
            {
                ColumnSet = new ColumnSet("scheduledstart"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("scheduledstart", ConditionOperator.GreaterThan, now),
                        new ConditionExpression("regardingobjectid", ConditionOperator.Equal, community.Id),
                        new ConditionExpression("new_eventtypes", ConditionOperator.Equal, 100000005)
                    }
                },
                Orders = { new OrderExpression("scheduledstart", OrderType.Ascending) },
                TopCount = 100
            }).Entities;
            foreach (var appointment in appointments)
            {
                var attendee = service.RetrieveMultiple(new QueryExpression("activityparty")
                {
                    ColumnSet = new ColumnSet("activitypartyid"),
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("activityid", ConditionOperator.Equal, appointment.Id),
                            new ConditionExpression("partyid", ConditionOperator.Equal, contactId),
                            new ConditionExpression("participationtypemask", ConditionOperator.Equal, 5)
                        }
                    },
                    TopCount = 1
                }).Entities.FirstOrDefault();
                if (attendee != null)
                {
                    meetingDate = appointment.GetAttributeValue<DateTime?>("scheduledstart")?.ToString();
                    break;
                }
            }
        }

        var street = apartment.GetAttributeValue<EntityReference>("new_ulica")?.Name ?? string.Empty;
        var postal = apartment.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Name ?? string.Empty;
        var countryName = countryRef?.Name ?? string.Empty;
        return new HomeScreenModel
        {
            ApartmentName = apartment.GetAttributeValue<string>("new_name"),
            ApartmentAddress = $"{postal}, {countryName}, {street}".Trim(' ', ','),
            PropertyBalance = $"{-balance:N2} {currency}",
            MonthlyRent = $"{rent:N2} {currency}",
            PaymentDueDate = due.ToString(),
            Payments = payments,
            MeetingDate = meetingDate
        };
    }

    public async Task<string> AddUserToStripeAsync(Guid contactId, CancellationToken ct = default)
    {
        var stripeKey = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"] ?? _configuration["StripeSecretKey"];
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

    private static UserProfileExtend MapContact(IOrganizationService service, Entity entity, CultureInfo culture)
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
                        "new_ulica", "new_numerbudynku", "new_miejscowo", "new_kodpocztowy",
                        "new_pastwo", "new_cennik"));
        }

        var companyStreet = account?.GetAttributeValue<EntityReference>("new_ulica")?.Name ?? streetRef?.Name;
        var companyNumber = account?.GetAttributeValue<EntityReference>("new_numerbudynku")?.Name
            ?? entity.GetAttributeValue<string>("new_budynek");
        var companyCity = account?.GetAttributeValue<EntityReference>("new_miejscowo")?.Name ?? cityRef?.Name;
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

            var serviceIds = links
                .Select(x => x.GetAttributeValue<EntityReference>("new_swiadczona_usluga")?.Id)
                .Where(id => id.HasValue)
                .Select(id => id.Value)
                .Distinct()
                .ToList();

            if (serviceIds.Count > 0)
            {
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

                var titles = subjects.ToDictionary(
                    s => s.Id,
                    s => s.GetAttributeValue<string>("title") ?? string.Empty);

                var translations = CrmValueHelpers.GetSubjectTranslations(
                    service, DictionariesRepository.GetLanguageOptionValue(culture));

                providedServices = serviceIds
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
    }
}
