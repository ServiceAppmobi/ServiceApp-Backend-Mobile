using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using RoyalApps.Areas.api.Receptionist;

namespace RoyalApps.Areas.API.Filters;

/// <summary>
/// Enforces the legacy AI Receptionist tenant boundary even though the
/// controller itself allows anonymous webhook callbacks. Access requires
/// the tenant's private x-api-key or a validated bearer identity belonging
/// to the stored tenant owner. The shared app Api-Key and request-body
/// UserId are deliberately not accepted as tenant ownership proof.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class ReceptionistTenantAuthorizeAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var tenantId = context.RouteData.Values.TryGetValue("tenantId", out var raw)
            ? Convert.ToString(raw)
            : null;

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            context.Result = new UnauthorizedObjectResult(new
            {
                error = "tenant_unauthorized",
                message = "Please sign in again to access your Receptionist account.",
                action = "sign_in"
            });
            return;
        }

        var tenant = ReceptionistStore.Instance.GetTenant(tenantId);
        if (tenant == null)
        {
            context.Result = new NotFoundObjectResult(new { error = "Tenant not found." });
            return;
        }

        var providedKey = context.HttpContext.Request.Headers["x-api-key"].FirstOrDefault();
        if (FixedTimeEquals(providedKey, tenant.ApiKey))
            return;

        var principal = context.HttpContext.User;
        if (principal?.Identity?.IsAuthenticated == true)
        {
            var authenticatedIds = principal.Claims
                .Where(c => c.Type == ClaimTypes.NameIdentifier
                    || c.Type == ClaimTypes.Name
                    || c.Type == ClaimTypes.Email
                    || c.Type == "sub"
                    || c.Type == "name"
                    || c.Type == "email")
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();

            if (!string.IsNullOrWhiteSpace(principal.Identity.Name))
                authenticatedIds.Add(principal.Identity.Name);

            // Older tenants may have been provisioned using a username,
            // email or phone rather than the Identity GUID. Resolve those
            // formats only from authenticated token identifiers.
            var linkage = ReceptionistStore.Instance.GetAccountLinkage(authenticatedIds);
            if (linkage.OwnerIds.Any(id =>
                string.Equals(id, tenant.OwnerUserId, StringComparison.OrdinalIgnoreCase)))
                return;
        }

        context.Result = new UnauthorizedObjectResult(new
        {
            error = "tenant_unauthorized",
            message = "Please sign in again to access your Receptionist account.",
            action = "sign_in"
        });
    }

    private static bool FixedTimeEquals(string? provided, string? expected)
    {
        if (string.IsNullOrWhiteSpace(provided) || string.IsNullOrWhiteSpace(expected))
            return false;

        var left = Encoding.UTF8.GetBytes(provided.Trim());
        var right = Encoding.UTF8.GetBytes(expected.Trim());
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}
