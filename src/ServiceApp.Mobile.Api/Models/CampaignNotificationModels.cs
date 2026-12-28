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
}

public sealed class NotificationInboxResponse
{
    public int UnreadCount { get; set; }
    public List<NotificationInboxItem> Items { get; set; } = new();
}
