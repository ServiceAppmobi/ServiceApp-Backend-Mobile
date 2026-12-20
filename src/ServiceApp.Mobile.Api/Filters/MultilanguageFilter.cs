using System.Globalization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using RoyalApps.Infrastructure.Localization;

namespace RoyalApps.Areas.api.Filters;

/// <summary>
/// Sets CurrentCulture and CurrentUICulture from the "culture" HTTP header,
/// matching legacy MultilanguageAttribute / MultilanguageFilter.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class MultilanguageAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var localization = context.HttpContext.RequestServices.GetService<ILocalizationService>();
        var cultureHeader = context.HttpContext.Request.Headers["culture"].FirstOrDefault();
        var culture = localization?.ResolveCulture(cultureHeader) ?? new CultureInfo("en-US");

        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        context.HttpContext.Items["Culture"] = culture;

        base.OnActionExecuting(context);
    }
}
