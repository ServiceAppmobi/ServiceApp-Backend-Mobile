using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Areas.API.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

public sealed class NotificationInboxController : ApiControllerBase
{
    private readonly ICampaignNotificationsRepository _notifications;
    private readonly IUserDetailsRepository _userDetails;
    private readonly IConfiguration _configuration;
    private readonly ICrmClientFactory _crmFactory;
    private readonly IServiceRepository _services;

    public NotificationInboxController(
        ICampaignNotificationsRepository notifications,
        IUserDetailsRepository userDetails,
        IConfiguration configuration, ICrmClientFactory crmFactory, IServiceRepository services)
    {
        _notifications = notifications;
        _userDetails = userDetails;
        _configuration = configuration;
        _crmFactory = crmFactory;
        _services = services;
    }

    [HttpGet]
    [RoyalApps.Areas.api.Filters.ApiAuthorize]
    public IActionResult GetInbox([FromQuery] int page = 1, [FromQuery] int pageSize = 30)
    {
        var user = _userDetails.GetByUserId(UserId);
        if (user == null || !Guid.TryParse(user.UserIdCrm, out var contactId))
            return Unauthorized();
        return Ok(_notifications.GetInbox(contactId, page, pageSize));
    }

    [HttpPost]
    [RoyalApps.Areas.api.Filters.ApiAuthorize]
    public IActionResult MarkRead([FromQuery] Guid notificationId)
    {
        var user = _userDetails.GetByUserId(UserId);
        if (user == null || !Guid.TryParse(user.UserIdCrm, out var contactId))
            return Unauthorized();
        return _notifications.MarkRead(notificationId, contactId) ? NoContent() : NotFound();
    }

    [HttpGet]
    [RoyalApps.Areas.api.Filters.ApiAuthorize]
    public IActionResult GetPromotion([FromQuery] Guid notificationId)
    {
        if (!TryGetContact(out var contactId)) return Unauthorized();
        var record = FindPromotion(contactId, notificationId);
        if (record == null || !PromotionLink.TryParse(record.GetAttributeValue<string>("new_deeplink") ?? "", out _, out _, out var expires))
            return NotFound();
        if (expires <= DateTimeOffset.UtcNow) return StatusCode(410, new { error = "Promotion expired." });
        var address = SavedAddress(contactId);
        if (address == null) return BadRequest(new { error = "Complete your saved profile address first." });
        return Ok(new { notificationId, title = record.GetAttributeValue<string>("new_title"), message = record.GetAttributeValue<string>("new_message"), address, expiresUtc = expires });
    }

    [HttpPost]
    [RoyalApps.Areas.api.Filters.ApiAuthorize]
    public IActionResult RequestPromotion([FromBody] PromotionOrderRequest request)
    {
        if (!TryGetContact(out var contactId)) return Unauthorized();
        if (request == null || request.NotificationId == Guid.Empty || request.StartDateTime < DateTimeOffset.UtcNow.AddMinutes(-5) ||
            request.EndDateTime <= request.StartDateTime || (request.Description?.Length ?? 0) > 4000)
            return BadRequest(new { error = "Invalid order dates or description." });
        var record = FindPromotion(contactId, request.NotificationId);
        if (record == null || !PromotionLink.TryParse(record.GetAttributeValue<string>("new_deeplink") ?? "", out var provider, out var service, out var expires))
            return NotFound();
        if (expires <= DateTimeOffset.UtcNow) return StatusCode(410, new { error = "Promotion expired." });
        if (SavedAddress(contactId) == null) return BadRequest(new { error = "Complete your saved profile address first." });
        try
        {
            var orderId = _services.RegisterPromotionRequest(contactId, request.NotificationId, new RegisterServiceModel
            {
                ServiceTypeId = service, ProviderIds = new() { provider }, PlaceType = "100000001",
                StartDateTime = request.StartDateTime.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                EndDateTime = request.EndDateTime.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                Description = request.Description ?? string.Empty
            });
            return Ok(new { orderId });
        }
        catch (ArgumentException) { return BadRequest(new { error = "Promoted service is no longer available." }); }
    }

    private bool TryGetContact(out Guid contactId)
    {
        contactId = Guid.Empty;
        var user = _userDetails.GetByUserId(UserId);
        return user != null && Guid.TryParse(user.UserIdCrm, out contactId);
    }

    private Entity? FindPromotion(Guid contactId, Guid notificationId)
    {
        var query = new QueryExpression("new_serviceappnotification") { ColumnSet = new ColumnSet("new_title", "new_message", "new_deeplink"), TopCount = 1 };
        query.Criteria.AddCondition("new_contact", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_serviceappnotificationid", ConditionOperator.Equal, notificationId);
        return _crmFactory.CreateOrganizationService().RetrieveMultiple(query).Entities.FirstOrDefault();
    }

    private string? SavedAddress(Guid contactId)
    {
        var contact = _crmFactory.CreateOrganizationService().Retrieve("contact", contactId,
            new ColumnSet("new_ulica", "new_miejscowosc", "new_kraj", "new_kodpocztowy", "address1_line2"));
        var street = contact.GetAttributeValue<EntityReference>("new_ulica")?.Name;
        var city = contact.GetAttributeValue<EntityReference>("new_miejscowosc")?.Name;
        var number = contact.GetAttributeValue<string>("address1_line2");
        if (string.IsNullOrWhiteSpace(street) || string.IsNullOrWhiteSpace(city) || string.IsNullOrWhiteSpace(number) ||
            contact.GetAttributeValue<EntityReference>("new_kraj") == null) return null;
        return string.Join(", ", new[] { street + " " + number, contact.GetAttributeValue<EntityReference>("new_kodpocztowy")?.Name, city }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    // Intended for a server-side Dataverse/Power Automate flow. Store the key in a
    // secure environment variable/connection, never in browser JavaScript or a mobile app.
    [HttpPost]
    [AllowAnonymous]
    public async Task<IActionResult> CreateCampaign([FromBody] CreateNotificationCampaignRequest request, CancellationToken cancellationToken)
    {
        var expected = _configuration["NotificationAdmin:ApiKey"];
        var supplied = Request.Headers["X-ServiceApp-Notification-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(supplied))
            return Unauthorized();

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        if (expectedBytes.Length != suppliedBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
            return Unauthorized();

        try
        {
            var result = await _notifications.CreateCampaignAsync(request, cancellationToken);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
