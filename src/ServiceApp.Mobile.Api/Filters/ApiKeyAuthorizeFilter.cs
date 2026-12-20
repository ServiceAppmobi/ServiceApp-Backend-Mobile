using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Localization;

namespace RoyalApps.Areas.api.Filters;

/// <summary>
/// Global API key authorization filter matching legacy ApiKeyAuthorizeAttribute.
/// Checks "Api-Key" request header when AppSettings:ValidateApiKey is true.
/// Skips endpoints decorated with [AllowAnonymous] or health/token endpoints.
/// </summary>
public class ApiKeyAuthorizeFilter : IAuthorizationFilter
{
    private readonly IConfiguration _configuration;
    private readonly ILocalizationService _localization;

    public ApiKeyAuthorizeFilter(IConfiguration configuration, ILocalizationService localization)
    {
        _configuration = configuration;
        _localization = localization;
    }

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var path = context.HttpContext.Request.Path.Value ?? string.Empty;
        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/Token", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
        {
            return;
        }

        var validateApiKeyRaw = _configuration["AppSettings:ValidateApiKey"] ?? _configuration["ValidateApiKey"] ?? "false";
        if (!bool.TryParse(validateApiKeyRaw, out var validateApiKey) || !validateApiKey)
        {
            return;
        }

        var expectedKey = _configuration["AppSettings:Api-Key"] ?? _configuration["Api-Key"];
        if (context.HttpContext.Request.Headers.TryGetValue("Api-Key", out var values)
            && string.Equals(values.FirstOrDefault(), expectedKey, StringComparison.Ordinal))
        {
            return;
        }

        var cultureHeader = context.HttpContext.Request.Headers["culture"].FirstOrDefault();
        var culture = _localization.ResolveCulture(cultureHeader);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;

        context.Result = new UnauthorizedObjectResult(new ErrorMessage
        {
            Code = CommonConsts.E503,
            Message = _localization.GetErrorCode($"E{CommonConsts.E503}", culture)
        });
    }
}
