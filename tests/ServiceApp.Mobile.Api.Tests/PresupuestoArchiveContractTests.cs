using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.API;
using RoyalApps.Repositories;

namespace ServiceApp.Mobile.Api.Tests;

public sealed class PresupuestoArchiveContractTests
{
    [Fact]
    public void ReceptionistCallStatusRoute_AcceptsPatchAndLegacyPut()
    {
        var action = typeof(ReceptionistController).GetMethod(nameof(ReceptionistController.UpdateCallStatus));
        Assert.NotNull(action);
        Assert.Contains(action!.GetCustomAttributes(inherit: true), attribute => attribute is HttpPatchAttribute);
        Assert.Contains(action.GetCustomAttributes(inherit: true), attribute => attribute is HttpPutAttribute);
        Assert.Contains(action.GetCustomAttributes<RouteAttribute>(), route =>
            route.Template == "/api/tenants/{tenantId}/calls/{callId}");
    }

    [Fact]
    public void PresupuestoArchiveController_ExposesMobileArchiveListAndDownloadRoutes()
    {
        var controller = typeof(PresupuestoArchiveController);
        AssertRoute(controller, nameof(PresupuestoArchiveController.Archive), typeof(HttpPostAttribute), "/api/Presupuesto/Archive");
        AssertRoute(controller, nameof(PresupuestoArchiveController.AllQuotes), typeof(HttpGetAttribute), "/api/Presupuesto/AllQuotes");
        AssertRoute(controller, nameof(PresupuestoArchiveController.Download), typeof(HttpGetAttribute), "/api/Presupuesto/Download/{id:guid}");
    }

    [Fact]
    public void PresupuestoPdf_PaginatesLongQuotesWithoutDroppingFinalItems()
    {
        var services = Enumerable.Range(1, 120)
            .Select(i => new PresupuestoArchiveLineItem($"Line item {i:000}", 10m))
            .ToArray();
        var request = new PresupuestoArchiveRequest(
            "Q-LONG", "Test Customer", "customer@example.com", "Electricista",
            "Calle Sol 12", "ServiceApp Demo", "Long quote", 1200m, "EUR", null,
            Services: services);

        var pdfType = typeof(Program).Assembly.GetType("RoyalApps.Repositories.QuotePdf", throwOnError: true)!;
        var create = pdfType.GetMethod("Create", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        var content = System.Text.Encoding.Latin1.GetString((byte[])create.Invoke(null, new object[] { request })!);
        var pageCount = System.Text.RegularExpressions.Regex.Match(content, @"/Count (\\d+)");

        Assert.True(pageCount.Success);
        Assert.True(int.Parse(pageCount.Groups[1].Value) > 3);
        Assert.Contains("Line item 120", content);
    }

    private static void AssertRoute(Type controller, string methodName, Type httpAttributeType, string route)
    {
        var action = controller.GetMethod(methodName);
        Assert.NotNull(action);
        Assert.Contains(action!.GetCustomAttributes(inherit: true), attribute => httpAttributeType.IsInstanceOfType(attribute));
        Assert.Contains(action.GetCustomAttributes<RouteAttribute>(), attribute => attribute.Template == route);
    }
}
