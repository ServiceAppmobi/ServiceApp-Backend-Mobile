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

namespace RoyalApps.Repositories;

public interface IRegisterRepository
{
    bool LoginExists(string login);
    Task<BaseOperationResult> RegisterCustomerAsync(RegisterModel request, CultureInfo culture, CancellationToken ct = default);
    Task<BaseOperationResult> RegisterServiceProviderAsync(RegisterServiceProviderModel request, CultureInfo culture, CancellationToken ct = default);
    BaseOperationResult SaveSmsVerificationCode(string phone, string code, CultureInfo culture);
    bool VerifySmsCode(string phone, string code);
    List<string> FindRegisteredContacts(List<string> phoneNumbers);
}

public class RegisterRepository : IRegisterRepository
{
    private readonly ICrmClientFactory _crmFactory;
    private readonly ILegacyIdentityService _identityService;
    private readonly ILocalizationService _localization;
    private readonly IConfiguration _configuration;

    public RegisterRepository(
        ICrmClientFactory crmFactory,
        ILegacyIdentityService identityService,
        ILocalizationService localization,
        IConfiguration configuration)
    {
        _crmFactory = crmFactory;
        _identityService = identityService;
        _localization = localization;
        _configuration = configuration;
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
        if (request == null || string.IsNullOrWhiteSpace(request.login) || string.IsNullOrWhiteSpace(request.password))
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E502,
                Message = _localization.GetErrorCode($"E{CommonConsts.E502}", culture)
            });
        }

        if (LoginExists(request.login))
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E105,
                Message = _localization.GetErrorCode($"E{CommonConsts.E105}", culture)
            });
        }

        var created = await _identityService.CreateUserAsync(request.login, request.password, request.email, request.phone, ct);
        if (!created)
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E109,
                Message = _localization.GetErrorCode($"E{CommonConsts.E109}", culture)
            });
        }

        var identityUser = await _identityService.FindByNameAsync(request.login, ct);
        var service = _crmFactory.CreateOrganizationService();

        var contact = new Entity("contact")
        {
            ["middlename"] = request.login,
            ["firstname"] = request.firstName ?? string.Empty,
            ["lastname"] = request.lastName ?? string.Empty,
            ["emailaddress1"] = request.email ?? string.Empty,
            ["mobilephone"] = request.phone ?? string.Empty,
            ["address1_line1"] = request.address ?? string.Empty,
            ["address1_city"] = request.city ?? string.Empty,
            ["address1_postalcode"] = request.postalCode ?? string.Empty,
            ["new_stanowisko"] = new OptionSetValue((int)AccountType.AppUser)
        };

        var contactId = service.Create(contact);
        if (identityUser != null)
        {
            await SaveUserDetailsMappingAsync(identityUser.Id, contactId.ToString(), null, request.login, request.email, request.phone, ct);
        }

        return new BaseOperationResult(true);
    }

    public async Task<BaseOperationResult> RegisterServiceProviderAsync(RegisterServiceProviderModel request, CultureInfo culture, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.login) || string.IsNullOrWhiteSpace(request.password))
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E502,
                Message = _localization.GetErrorCode($"E{CommonConsts.E502}", culture)
            });
        }

        if (LoginExists(request.login))
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E105,
                Message = _localization.GetErrorCode($"E{CommonConsts.E105}", culture)
            });
        }

        var created = await _identityService.CreateUserAsync(request.login, request.password, request.email, request.phone, ct);
        if (!created)
        {
            return new BaseOperationResult(false, new ErrorMessage
            {
                Code = CommonConsts.E109,
                Message = _localization.GetErrorCode($"E{CommonConsts.E109}", culture)
            });
        }

        var identityUser = await _identityService.FindByNameAsync(request.login, ct);
        var service = _crmFactory.CreateOrganizationService();

        var account = new Entity("account")
        {
            ["name"] = string.IsNullOrWhiteSpace(request.companyName) ? $"{request.firstName} {request.lastName}".Trim() : request.companyName,
            ["emailaddress1"] = request.email ?? string.Empty,
            ["telephone1"] = request.phone ?? string.Empty,
            ["description"] = request.description ?? string.Empty,
            ["businesstypecode"] = new OptionSetValue(100000001),
            ["address1_line1"] = request.address ?? string.Empty,
            ["address1_city"] = request.city ?? string.Empty,
            ["address1_postalcode"] = request.postalCode ?? string.Empty
        };

        if (request.distanceArea.HasValue)
            account["new_obszardzialalnosci"] = new OptionSetValue(request.distanceArea.Value);
        if (request.latitude.HasValue)
            account["address1_latitude"] = request.latitude.Value;
        if (request.longitude.HasValue)
            account["address1_longitude"] = request.longitude.Value;

        var accountId = service.Create(account);

        var contact = new Entity("contact")
        {
            ["middlename"] = request.login,
            ["firstname"] = request.firstName ?? string.Empty,
            ["lastname"] = request.lastName ?? string.Empty,
            ["emailaddress1"] = request.email ?? string.Empty,
            ["mobilephone"] = request.phone ?? string.Empty,
            ["parentcustomerid"] = new EntityReference("account", accountId),
            ["new_stanowisko"] = new OptionSetValue((int)AccountType.ServiceProvider)
        };

        if (request.latitude.HasValue)
            contact["new_latgeo"] = request.latitude.Value.ToString(CultureInfo.InvariantCulture);
        if (request.longitude.HasValue)
            contact["new_lnggeo"] = request.longitude.Value.ToString(CultureInfo.InvariantCulture);

        var contactId = service.Create(contact);
        service.Update(new Entity("account", accountId)
        {
            ["primarycontactid"] = new EntityReference("contact", contactId)
        });

        foreach (var serviceTypeId in (request.serviceTypes ?? new List<Guid>()).Where(x => x != Guid.Empty).Distinct())
        {
            var subject = service.Retrieve("subject", serviceTypeId, new ColumnSet("title"));
            var existingService = service.RetrieveMultiple(new QueryExpression("new_swiadczona_usuga")
            {
                ColumnSet = new ColumnSet(false),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("new_klient", ConditionOperator.Equal, accountId),
                        new ConditionExpression("new_swiadczona_usluga", ConditionOperator.Equal, serviceTypeId)
                    }
                }
            }).Entities.FirstOrDefault();

            if (existingService == null)
            {
                service.Create(new Entity("new_swiadczona_usuga")
                {
                    ["new_name"] = subject.GetAttributeValue<string>("title") ?? string.Empty,
                    ["new_klient"] = new EntityReference("account", accountId),
                    ["new_swiadczona_usluga"] = new EntityReference("subject", serviceTypeId)
                });
            }
        }

        if (identityUser != null)
        {
            await SaveUserDetailsMappingAsync(identityUser.Id, contactId.ToString(), accountId.ToString(), request.login, request.email, request.phone, ct);
        }

        return new BaseOperationResult(true);
    }

    public BaseOperationResult SaveSmsVerificationCode(string phone, string code, CultureInfo culture)
    {
        var service = _crmFactory.CreateOrganizationService();
        var entity = new Entity("new_kodweryfikacyjny")
        {
            ["new_name"] = phone,
            ["new_kodweryfikacyjny"] = code
        };
        service.Create(entity);
        return new BaseOperationResult(true);
    }

    public bool VerifySmsCode(string phone, string code)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(code)) return false;

        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_kodweryfikacyjny")
        {
            ColumnSet = new ColumnSet("new_kodweryfikacyjny"),
            TopCount = 1,
            Criteria = new FilterExpression
            {
                Conditions =
                {
                    new ConditionExpression("new_name", ConditionOperator.Equal, phone),
                    new ConditionExpression("new_kodweryfikacyjny", ConditionOperator.Equal, code)
                }
            }
        };
        return service.RetrieveMultiple(query).Entities.Any();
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
