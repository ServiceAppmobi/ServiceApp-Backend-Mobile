using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Localization;

namespace RoyalApps.Areas.api.Filters;

/// <summary>
/// Claims &amp; role authorization attribute matching legacy ApiAuthorizeAttribute.
/// Validates authenticated Bearer principal and optional AccountType roles, returning HTTP 401 + E501.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public class ApiAuthorizeAttribute : Attribute, IAuthorizationFilter
{
    private readonly List<AccountType> _permittedRoles;

    public ApiAuthorizeAttribute(params AccountType[] roles)
    {
        _permittedRoles = roles?.ToList() ?? new List<AccountType>();
    }

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            SetUnauthorized(context);
            return;
        }

        if (_permittedRoles.Count == 0)
        {
            return;
        }

        var roleValue = user.Claims
            .Where(c => c.Type == CommonConsts.ClaimsRoleName)
            .Select(c => c.Value)
            .FirstOrDefault();

        if (!_permittedRoles.Any(r => ((int)r).ToString() == roleValue))
        {
            SetUnauthorized(context);
        }
    }

    private static void SetUnauthorized(AuthorizationFilterContext context)
    {
        var localization = context.HttpContext.RequestServices.GetRequiredService<ILocalizationService>();
        var cultureHeader = context.HttpContext.Request.Headers["culture"].FirstOrDefault();
        var culture = localization.ResolveCulture(cultureHeader);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;

        context.Result = new UnauthorizedObjectResult(new ErrorMessage
        {
            Code = CommonConsts.E501,
            Message = localization.GetErrorCode($"E{CommonConsts.E501}", culture)
        });
    }
}
