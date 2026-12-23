using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Infrastructure.Localization;
using RoyalApps.Infrastructure.SharePoint;

namespace RoyalApps.Repositories;

public interface IRegisterRepository
{
    bool LoginExists(string login);
    Task<BaseOperationResult> RegisterCustomerAsync(RegisterModel request, CultureInfo culture, CancellationToken ct = default);
    Task<BaseOperationResult> RegisterServiceProviderAsync(RegisterServiceProviderModel request, CultureInfo culture, CancellationToken ct = default);
    Task<BaseOperationResult> SaveSmsVerificationCodeAsync(string phone, string code, CultureInfo culture, CancellationToken ct = default);
    bool VerifySmsCode(string phone, string code);
    List<string> FindRegisteredContacts(List<string> phoneNumbers);
}

public class RegisterRepository : IRegisterRepository
{
    private readonly ICrmClientFactory _crmFactory;
    private readonly ILegacyIdentityService _identityService;
    private readonly ILocalizationService _localization;
    private readonly IConfiguration _configuration;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IContactDocumentService _contactDocuments;
    private readonly ILogger<RegisterRepository> _logger;

    public RegisterRepository(
        ICrmClientFactory crmFactory,
        ILegacyIdentityService identityService,
        ILocalizationService localization,
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        IContactDocumentService contactDocuments,
        ILogger<RegisterRepository> logger)
    {
        _crmFactory = crmFactory;
        _identityService = identityService;
        _localization = localization;
        _configuration = configuration;
        _httpClientFactory = httpClientFactory;
        _contactDocuments = contactDocuments;
        _logger = logger;
    }

    public bool LoginExists(string login)
    {
        if (string.IsNullOrWhiteSpace(login)) return false;

        var user = _identityService.FindByNameAsync(login).GetAwaiter().GetResult();
        if (user != null) return true;

        if (!_crmFactory.IsConfigured) return false;
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("middlename", ConditionOperator.Equal, login) }
            }
        };
        return service.RetrieveMultiple(query).Entities.Any();
    }

    public async Task<BaseOperationResult> RegisterCustomerAsync(RegisterModel request, CultureInfo culture, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.login) ||
            string.IsNullOrWhiteSpace(request.password) || string.IsNullOrWhiteSpace(request.code) ||
            !Guid.TryParse(request.countryId, out var countryId))
            return RegistrationFailure(CommonConsts.E502, "Registration details are incomplete.");

        if (LoginExists(request.login))
            return RegistrationFailure(CommonConsts.E105, _localization.GetErrorCode($"E{CommonConsts.E105}", culture));

        var service = _crmFactory.CreateOrganizationService();
        Entity country;
        try { country = service.Retrieve("new_panstwo", countryId, new ColumnSet("new_prefix")); }
        catch { return RegistrationFailure(CommonConsts.E083, "The selected country is not configured."); }

        var phone = NormalizePhone(request.phone, country.GetAttributeValue<EntityReference>("new_prefix")?.Name);
        if (string.IsNullOrWhiteSpace(phone))
            return RegistrationFailure(CommonConsts.E502, "A valid phone number is required.");

        var verification = FindUnusedVerification(service, phone, request.code);
        if (verification == null)
            return RegistrationFailure(CommonConsts.E107, "The SMS verification code is invalid or has expired.");

        var created = await _identityService.CreateUserAsync(request.login, request.password, request.email, phone, ct);
        if (!created)
            return RegistrationFailure(CommonConsts.E109, _localization.GetErrorCode($"E{CommonConsts.E109}", culture));

        var identityUser = await _identityService.FindByNameAsync(request.login, ct);
        if (identityUser == null)
            return RegistrationFailure(CommonConsts.E109, "The registered identity account could not be loaded.");

        var cityId = CreateNamedLookup(service, "new_miejscowosc", request.city);
        var streetId = CreateNamedLookup(service, "new_adres", request.street);
        var postalId = CreateNamedLookup(service, "new_kodpocztowy", request.postalCode);
        var accountType = int.TryParse(request.accountType, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedType)
            ? parsedType : (int)AccountType.AppUser;
        var contact = new Entity("contact")
        {
            ["middlename"] = request.login,
            ["firstname"] = request.name ?? request.firstName ?? string.Empty,
            ["lastname"] = request.surname ?? request.lastName ?? string.Empty,
            ["emailaddress1"] = request.email ?? string.Empty,
            ["telephone1"] = phone,
            ["mobilephone"] = phone,
            ["new_kraj"] = new EntityReference("new_panstwo", countryId),
            ["new_stanowisko"] = new OptionSetValue(accountType),
            ["new_jezyk"] = new OptionSetValue(DictionariesRepository.GetLanguageOptionValue(culture))
        };
        if (cityId.HasValue) contact["new_miejscowosc"] = new EntityReference("new_miejscowosc", cityId.Value);
        if (streetId.HasValue) contact["new_ulica"] = new EntityReference("new_adres", streetId.Value);
        if (postalId.HasValue) contact["new_kodpocztowy"] = new EntityReference("new_kodpocztowy", postalId.Value);
        if (!string.IsNullOrWhiteSpace(request.number)) contact["new_budynek"] = request.number;
        var latitude = request.lat ?? request.latitude;
        var longitude = request.lng ?? request.longitude;
        if (latitude.HasValue) contact["new_latgeo"] = latitude.Value.ToString(CultureInfo.InvariantCulture);
        if (longitude.HasValue) contact["new_lnggeo"] = longitude.Value.ToString(CultureInfo.InvariantCulture);

        var contactId = service.Create(contact);
        await TryProvisionContactFoldersAsync(contactId, ct);
        service.Update(new Entity("new_kodweryfikacyjny", verification.Id)
        {
            ["new_datawykorzystania"] = DateTime.UtcNow
        });
        await SaveUserDetailsMappingAsync(identityUser.Id, contactId.ToString(), null, request.login, request.email, phone, ct);
        return new BaseOperationResult(true);
    }

    public async Task<BaseOperationResult> RegisterServiceProviderAsync(RegisterServiceProviderModel request, CultureInfo culture, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.login) ||
            string.IsNullOrWhiteSpace(request.password) || string.IsNullOrWhiteSpace(request.code) ||
            !Guid.TryParse(request.countryId, out var countryId))
            return RegistrationFailure(CommonConsts.E502, "Provider registration details are incomplete.");

        if (LoginExists(request.login))
            return RegistrationFailure(CommonConsts.E105, _localization.GetErrorCode($"E{CommonConsts.E105}", culture));

        var areaText = request.companyBusinessArea;
        if (!int.TryParse(areaText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var businessArea))
            businessArea = request.distanceArea ?? -1;
        if (businessArea < 0)
            return RegistrationFailure(CommonConsts.E114, "A valid business coverage area is required.");

        var serviceIds = (request.ProvidedServices ?? new List<RegisterServiceTypeModel>())
            .Select(x => Guid.TryParse(x?.serviceId, out var id) ? id : Guid.Empty)
            .Concat(request.serviceTypes ?? new List<Guid>())
            .Where(x => x != Guid.Empty).Distinct().ToList();
        if (serviceIds.Count == 0)
            return RegistrationFailure(CommonConsts.E113, "At least one service category is required.");

        var service = _crmFactory.CreateOrganizationService();
        Entity country;
        try { country = service.Retrieve("new_panstwo", countryId, new ColumnSet("new_prefix", "new_cennik")); }
        catch { return RegistrationFailure(CommonConsts.E164, "The selected country is not configured."); }
        var priceList = country.GetAttributeValue<EntityReference>("new_cennik");
        if (priceList == null)
            return RegistrationFailure(CommonConsts.E164, "The selected country has no provider price list.");

        foreach (var serviceId in serviceIds)
        {
            try { service.Retrieve("subject", serviceId, new ColumnSet("subjectid")); }
            catch { return RegistrationFailure(CommonConsts.E113, "One or more selected service categories are invalid."); }
        }

        var phone = NormalizePhone(request.phone, country.GetAttributeValue<EntityReference>("new_prefix")?.Name);
        if (string.IsNullOrWhiteSpace(phone))
            return RegistrationFailure(CommonConsts.E502, "A valid phone number is required.");

        var verification = FindUnusedVerification(service, phone, request.code);
        if (verification == null)
            return RegistrationFailure(CommonConsts.E107, "The SMS verification code is invalid or has expired.");

        var created = await _identityService.CreateUserAsync(request.login, request.password, request.email, phone, ct);
        if (!created)
            return RegistrationFailure(CommonConsts.E109, _localization.GetErrorCode($"E{CommonConsts.E109}", culture));
        var identityUser = await _identityService.FindByNameAsync(request.login, ct);
        if (identityUser == null)
            return RegistrationFailure(CommonConsts.E109, "The registered identity account could not be loaded.");

        var cityId = CreateNamedLookup(service, "new_miejscowosc", request.city);
        var streetId = CreateNamedLookup(service, "new_adres", request.street);
        var postalId = CreateNamedLookup(service, "new_kodpocztowy", request.postalCode);
        var numberId = CreateNamedLookup(service, "new_numerbloku", request.number);

        var contact = new Entity("contact")
        {
            ["middlename"] = request.login,
            ["firstname"] = request.name ?? request.firstName ?? string.Empty,
            ["lastname"] = request.surname ?? request.lastName ?? string.Empty,
            ["emailaddress1"] = request.email ?? string.Empty,
            ["telephone1"] = phone,
            ["mobilephone"] = phone,
            ["new_kraj"] = new EntityReference("new_panstwo", countryId),
            ["new_stanowisko"] = new OptionSetValue((int)AccountType.ServiceProvider),
            ["new_jezyk"] = new OptionSetValue(DictionariesRepository.GetLanguageOptionValue(culture))
        };
        if (cityId.HasValue) contact["new_miejscowosc"] = new EntityReference("new_miejscowosc", cityId.Value);
        if (streetId.HasValue) contact["new_ulica"] = new EntityReference("new_adres", streetId.Value);
        if (postalId.HasValue) contact["new_kodpocztowy"] = new EntityReference("new_kodpocztowy", postalId.Value);
        if (!string.IsNullOrWhiteSpace(request.number)) contact["new_budynek"] = request.number;
        var latitude = request.lat ?? request.latitude;
        var longitude = request.lng ?? request.longitude;
        if (latitude.HasValue) contact["new_latgeo"] = latitude.Value.ToString(CultureInfo.InvariantCulture);
        if (longitude.HasValue) contact["new_lnggeo"] = longitude.Value.ToString(CultureInfo.InvariantCulture);

        var contactId = service.Create(contact);
        await TryProvisionContactFoldersAsync(contactId, ct);
        var account = new Entity("account")
        {
            ["name"] = request.companyName ?? $"{request.name ?? request.firstName} {request.surname ?? request.lastName}".Trim(),
            ["emailaddress1"] = request.email ?? string.Empty,
            ["new_telefonkomrkowy"] = phone,
            ["primarycontactid"] = new EntityReference("contact", contactId),
            ["new_produkt"] = new EntityReference("product", Guid.Parse("16E0FAD5-357B-E511-80F0-3863BB358FA8")),
            ["new_jednostkabiznesowa"] = new EntityReference("businessunit", Guid.Parse("D4CBD43D-E24D-E111-91F8-1CC1DE6D1BD7")),
            ["new_ty"] = new OptionSetValue(100000003),
            ["businesstypecode"] = new OptionSetValue(100000001),
            ["new_statuskonta"] = new OptionSetValue(100000004),
            ["new_typkonta"] = new OptionSetValue(100000000),
            ["new_cennik"] = priceList,
            ["new_obszardzialalnosci"] = new OptionSetValue(businessArea),
            ["new_nip"] = request.companyNIP ?? request.nip ?? string.Empty,
            ["description"] = request.companyDesc ?? request.description ?? string.Empty
        };
        if (cityId.HasValue) account["new_miejscowosc"] = new EntityReference("new_miejscowosc", cityId.Value);
        if (streetId.HasValue) account["new_ulica"] = new EntityReference("new_adres", streetId.Value);
        if (postalId.HasValue) account["new_kodpocztowy"] = new EntityReference("new_kodpocztowy", postalId.Value);
        if (numberId.HasValue) account["new_numerbudynku"] = new EntityReference("new_numerbloku", numberId.Value);
        account["new_pastwo"] = new EntityReference("new_panstwo", countryId);
        var accountId = service.Create(account);

        foreach (var serviceId in serviceIds)
        {
            service.Create(new Entity("new_swiadczona_usuga")
            {
                ["new_klient"] = new EntityReference("account", accountId),
                ["new_swiadczona_usluga"] = new EntityReference("subject", serviceId)
            });
        }

        service.Update(new Entity("new_kodweryfikacyjny", verification.Id)
        {
            ["new_datawykorzystania"] = DateTime.UtcNow
        });
        await SaveUserDetailsMappingAsync(identityUser.Id, contactId.ToString(), accountId.ToString(), request.login, request.email, phone, ct);
        return new BaseOperationResult(true);
    }

    
    private async Task TryProvisionContactFoldersAsync(Guid contactId, CancellationToken ct)
    {
        try
        {
            await _contactDocuments.EnsureContactFoldersAsync(contactId, ct);
            _logger.LogInformation("Provisioned SharePoint folders for newly registered CRM contact {ContactId}.", contactId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // CRM registration must not be rolled back because SharePoint is temporarily unavailable.
            // Every document API retries idempotent provisioning before serving a contact's files.
            _logger.LogError(ex, "SharePoint folder provisioning failed for newly registered CRM contact {ContactId}; it will be retried on first document access.", contactId);
        }
    }

    private static BaseOperationResult RegistrationFailure(string code, string message) =>
        new(false, new ErrorMessage { Code = code, Message = message });

    private static Guid? CreateNamedLookup(IOrganizationService service, string entityName, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var query = new QueryExpression(entityName)
        {
            ColumnSet = new ColumnSet("new_name"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_name", ConditionOperator.Equal, value.Trim()) }
            }
        };
        var existing = service.RetrieveMultiple(query).Entities.FirstOrDefault();
        if (existing != null) return existing.Id;
        return service.Create(new Entity(entityName) { ["new_name"] = value.Trim() });
    }

    private static string NormalizePhone(string phone, string prefix)
    {
        var digits = System.Text.RegularExpressions.Regex.Replace(phone ?? string.Empty, @"[^0-9]", "");
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        var prefixDigits = System.Text.RegularExpressions.Regex.Replace(prefix ?? string.Empty, @"[^0-9]", "");
        if (digits.Length == 0) return null;
        if (prefixDigits.Length > 0 && !digits.StartsWith(prefixDigits, StringComparison.Ordinal))
            digits = prefixDigits + digits.TrimStart('0');
        return "+" + digits;
    }

    private static Entity FindUnusedVerification(IOrganizationService service, string phone, string code)
    {
        var digits = System.Text.RegularExpressions.Regex.Replace(phone ?? string.Empty, @"[^0-9]", "");
        var query = new QueryExpression("new_kodweryfikacyjny")
        {
            ColumnSet = new ColumnSet("new_kodweryfikacyjny", "new_name", "new_datawykorzystania"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_kodweryfikacyjny", ConditionOperator.Equal, code),
                    new ConditionExpression("new_datawykorzystania", ConditionOperator.Null)
                }
            },
            Orders = { new OrderExpression("createdon", OrderType.Descending) }
        };
        return service.RetrieveMultiple(query).Entities.FirstOrDefault(e =>
        {
            var stored = System.Text.RegularExpressions.Regex.Replace(
                e.GetAttributeValue<string>("new_name") ?? string.Empty, @"[^0-9]", "");
            return stored == digits;
        });
    }

    public async Task<BaseOperationResult> SaveSmsVerificationCodeAsync(
        string phone, string code, CultureInfo culture, CancellationToken ct = default)
    {
        var digits = System.Text.RegularExpressions.Regex.Replace(phone ?? string.Empty, @"[^0-9]", "");
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        if (digits.Length < 7 || string.IsNullOrWhiteSpace(code))
            return RegistrationFailure(CommonConsts.E502, "A valid phone number is required.");

        var sid = _configuration["TwilioAccountSid"] ?? _configuration["Twilio:AccountSid"] ?? _configuration["AppSettings:TwilioAccountSid"];
        var token = _configuration["TwilioAuthToken"] ?? _configuration["Twilio:AuthToken"] ?? _configuration["AppSettings:TwilioAuthToken"];
        var from = _configuration["TwilioPhoneNumber"] ?? _configuration["Twilio:PhoneNumber"] ?? _configuration["AppSettings:TwilioPhoneNumber"];
        var message = culture?.TwoLetterISOLanguageName?.ToLowerInvariant() switch
        {
            "pl" => $"Kod weryfikacyjny ServiceApp: {code}",
            "es" => $"Código de verificación de ServiceApp: {code}",
            "fr" => $"Code de vérification ServiceApp : {code}",
            "pt" => $"Código de verificação ServiceApp: {code}",
            _ => $"Your ServiceApp verification code is: {code}"
        };

        var sent = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(sid) && !string.IsNullOrWhiteSpace(token))
            {
                var client = _httpClientFactory.CreateClient();
                var auth = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{sid.Trim()}:{token.Trim()}"));
                var whatsappEnabled = bool.TryParse(_configuration["WhatsAppOtpEnabled"] ?? _configuration["AppSettings:WhatsAppOtpEnabled"], out var enabled) && enabled;
                var whatsappFrom = _configuration["TwilioWhatsAppFrom"] ?? _configuration["AppSettings:TwilioWhatsAppFrom"];
                var templateSid = _configuration["WhatsAppAuthTemplateSid"] ?? _configuration["AppSettings:WhatsAppAuthTemplateSid"];

                if (whatsappEnabled && !string.IsNullOrWhiteSpace(whatsappFrom) && !string.IsNullOrWhiteSpace(templateSid))
                {
                    var variableKey = _configuration["WhatsAppOtpCodeVariable"] ?? _configuration["AppSettings:WhatsAppOtpCodeVariable"] ?? "1";
                    using var waRequest = new HttpRequestMessage(HttpMethod.Post,
                        $"https://api.twilio.com/2010-04-01/Accounts/{Uri.EscapeDataString(sid.Trim())}/Messages.json");
                    waRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", auth);
                    waRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["From"] = "whatsapp:" + NormalizeE164(whatsappFrom),
                        ["To"] = "whatsapp:+" + digits,
                        ["ContentSid"] = templateSid.Trim(),
                        ["ContentVariables"] = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { [variableKey] = code })
                    });
                    using var waResponse = await client.SendAsync(waRequest, ct);
                    sent = waResponse.IsSuccessStatusCode;
                }

                if (!sent && !string.IsNullOrWhiteSpace(from))
                {
                    using var smsRequest = new HttpRequestMessage(HttpMethod.Post,
                        $"https://api.twilio.com/2010-04-01/Accounts/{Uri.EscapeDataString(sid.Trim())}/Messages.json");
                    smsRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", auth);
                    smsRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["From"] = from.Trim(),
                        ["To"] = "+" + digits,
                        ["Body"] = message
                    });
                    using var smsResponse = await client.SendAsync(smsRequest, ct);
                    sent = smsResponse.IsSuccessStatusCode;
                }
            }

            var crm = _crmFactory.CreateOrganizationService();
            if (!sent)
            {
                // Existing legacy password-reset flow uses this Dynamics SMS queue.
                // Keep registration verification on the same supported channel when
                // direct Twilio settings are absent or delivery is unavailable.
                var smsId = crm.Create(new Entity("posms_smsmessage")
                {
                    ["posms_phonenumber"] = "+" + digits,
                    ["subject"] = message
                });
                crm.Update(new Entity("posms_smsmessage", smsId) { ["statecode"] = new OptionSetValue(1) });
            }

            crm.Create(new Entity("new_kodweryfikacyjny")
            {
                ["new_name"] = "+" + digits,
                ["new_kodweryfikacyjny"] = code
            });
            return new BaseOperationResult(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return RegistrationFailure(CommonConsts.E004, "SMS verification is temporarily unavailable.");
        }
    }

    private static string NormalizeE164(string phone)
    {
        var digits = System.Text.RegularExpressions.Regex.Replace(phone ?? string.Empty, @"[^0-9]", "");
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        return "+" + digits;
    }

    public bool VerifySmsCode(string phone, string code)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(code)) return false;
        var digits = System.Text.RegularExpressions.Regex.Replace(phone, @"[^0-9]", "");
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];

        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_kodweryfikacyjny")
        {
            ColumnSet = new ColumnSet("new_kodweryfikacyjny", "new_name", "new_datawykorzystania"),
            TopCount = 20,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_kodweryfikacyjny", ConditionOperator.Equal, code),
                    new ConditionExpression("new_datawykorzystania", ConditionOperator.Null)
                }
            },
            Orders = { new OrderExpression("createdon", OrderType.Descending) }
        };
        return service.RetrieveMultiple(query).Entities.Any(e =>
        {
            var stored = System.Text.RegularExpressions.Regex.Replace(
                e.GetAttributeValue<string>("new_name") ?? string.Empty, @"[^0-9]", "");
            return stored == digits;
        });
    }

    public List<string> FindRegisteredContacts(List<string> phoneNumbers)
    {
        if (phoneNumbers == null || phoneNumbers.Count == 0) return new List<string>();

        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("mobilephone"),
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("mobilephone", ConditionOperator.In, phoneNumbers.Cast<object>().ToArray())
                }
            }
        };

        return service.RetrieveMultiple(query).Entities
            .Select(e => e.GetAttributeValue<string>("mobilephone"))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct()
            .ToList();
    }

    private async Task SaveUserDetailsMappingAsync(string userId, string contactIdCrm, string accountIdCrm, string userName, string userEmail, string userPhone, CancellationToken ct)
    {
        var cs = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs) || cs.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            return;

        await using var conn = new SqlConnection(cs);
        const string sql = @"
            INSERT INTO AspNetUserDetails (userid, useridcrm, accountidcrm, username, useremail, userphone)
            VALUES (@UserId, @UserIdCrm, @AccountIdCrm, @UserName, @UserEmail, @UserPhone)";
        await conn.ExecuteAsync(new CommandDefinition(sql, new
        {
            UserId = userId,
            UserIdCrm = contactIdCrm,
            AccountIdCrm = accountIdCrm,
            UserName = userName,
            UserEmail = userEmail,
            UserPhone = userPhone
        }, cancellationToken: ct));
    }
}
