using System.ComponentModel.DataAnnotations;

namespace RoyalApps.Areas.api.Models.NotificationsModel;

public sealed class CreateNotificationCampaignRequest
{
    [Required, StringLength(120)]
    public string Title { get; set; } = string.Empty;

    [Required, StringLength(4000)]
    public string Message { get; set; } = string.Empty;

    [StringLength(10)]
    public string Language { get; set; } = "all";

    [StringLength(500)]
    public string DeepLink { get; set; } = string.Empty;

    // all | contact | contacts
    [Required]
    public string Audience { get; set; } = "all";

    public Guid? CampaignId { get; set; }
    public Guid? ContactId { get; set; }
    public List<Guid> ContactIds { get; set; } = new();

    // When supplied, campaign dispatch uses the same geographic audience resolver as the promotion preview.
    public Guid? PromotionProviderContactId { get; set; }
    public double? PromotionRadiusKm { get; set; }
    // Caps the promotion audience to the nearest N resolved contacts (paid quantity).
    public int? PromotionMaxRecipients { get; set; }

    // all | Android | iOS
    public string Platform { get; set; } = "all";

    public string OperatingSystemVersion { get; set; } = string.Empty;
    public string ServiceAppVersion { get; set; } = string.Empty;
}

public sealed class NotificationInboxItem
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Language { get; set; } = string.Empty;
    public string DeepLink { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public bool IsRead { get; set; }
}

public sealed class NotificationCampaignResult
{
    public Guid CampaignId { get; set; }
    public int TargetedContacts { get; set; }
    public int InboxRecordsCreated { get; set; }
    public int PushAccepted { get; set; }
    public int PushFailed { get; set; }
    public int AcceptedContacts { get; set; }
    public int FailedContacts { get; set; }
    public int NoDeviceContacts { get; set; }
}

public sealed class NotificationInboxResponse
{
    public int UnreadCount { get; set; }
    public List<NotificationInboxItem> Items { get; set; } = new();
}

public sealed class PromotionOrderRequest
{
    public Guid NotificationId { get; set; }
    public DateTimeOffset StartDateTime { get; set; }
    public DateTimeOffset EndDateTime { get; set; }
    public string Description { get; set; } = string.Empty;
}

// Stored in the recipient's CRM notification. The server trusts only its
// persisted copy, never provider/service/expiry values supplied by the app.
public static class PromotionLink
{
    public static string Create(Guid providerId, Guid serviceId, DateTimeOffset expiresUtc) =>
        $"serviceapp://promotion/{providerId:D}/{serviceId:D}/{expiresUtc.ToUnixTimeSeconds()}";

    public static bool TryParse(string value, out Guid providerId, out Guid serviceId, out DateTimeOffset expiresUtc)
    {
        providerId = Guid.Empty;
        serviceId = Guid.Empty;
        expiresUtc = default;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != "serviceapp" || uri.Host != "promotion" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 3 || !Guid.TryParse(parts[0], out providerId) || providerId == Guid.Empty ||
            !Guid.TryParse(parts[1], out serviceId) || serviceId == Guid.Empty ||
            !long.TryParse(parts[2], out var seconds) || seconds < 0 || seconds > 253402300799L) return false;
        expiresUtc = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }
}
