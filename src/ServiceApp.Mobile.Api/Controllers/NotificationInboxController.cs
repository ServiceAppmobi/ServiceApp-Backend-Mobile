using System.Security.Cryptography;
using System.Text;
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

    public NotificationInboxController(
        ICampaignNotificationsRepository notifications,
        IUserDetailsRepository userDetails,
        IConfiguration configuration)
    {
        _notifications = notifications;
        _userDetails = userDetails;
        _configuration = configuration;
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

    // Intended for a server-side Dataverse/Power Automate flow. The key must be stored
    // in a secure environment variable/connection, never in a browser script or mobile app.
    [HttpPost]
    [AllowAnonymous]
    public IActionResult CreateCampaign([FromBody] CreateNotificationCampaignRequest request)
    {
        var expected = _configuration["NotificationAdmin:ApiKey"];
        var supplied = Request.Headers["X-ServiceApp-Notification-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(supplied)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied)))
            return Unauthorized();

        try
        {
            return Ok(_notifications.CreateCampaign(request));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
