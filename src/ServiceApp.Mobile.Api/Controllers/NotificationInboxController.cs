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
