using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using RoyalApps.Infrastructure.Crm;

namespace RoyalApps.Infrastructure.Notifications;

/// <summary>
/// Idempotently provisions the Dataverse tables used by the CRM-managed
/// notification inbox and campaigns. Existing Contact fields are only checked,
/// never duplicated or renamed.
/// </summary>
public sealed class DataverseNotificationSchemaProvisioner
{
    private const int LabelLanguage = 1033;
    private readonly ICrmClientFactory _crmFactory;
    private readonly ILogger<DataverseNotificationSchemaProvisioner> _logger;
    private readonly Dictionary<string, HashSet<string>> _attributeCache = new(StringComparer.OrdinalIgnoreCase);

    public DataverseNotificationSchemaProvisioner(
        ICrmClientFactory crmFactory,
        ILogger<DataverseNotificationSchemaProvisioner> logger)
    {
        _crmFactory = crmFactory;
        _logger = logger;
    }

    public void EnsureSchema()
    {
        // Refresh metadata on every retry so a timeout after a successful CRM write
        // cannot leave the in-memory cache hiding a component that now exists.
        _attributeCache.Clear();
        var service = _crmFactory.CreateOrganizationService();

        // Check the existing Contact schema before attempting any custom-table
        // creation so field mapping is still verified if Dataverse is import-locked.
        VerifyExistingContactFields(service);

        var inbox = EnsureEntity(service, "new_ServiceAppNotification",
            "ServiceApp Notification", "ServiceApp Notifications");
        EnsureString(service, inbox, "new_Title", "Title", 120);
        EnsureString(service, inbox, "new_Message", "Message", 4000, multiline: true);
        EnsureString(service, inbox, "new_Language", "Language", 10);
        EnsureString(service, inbox, "new_DeepLink", "Deep Link", 500);
        EnsureDateTime(service, inbox, "new_CreatedUtc", "Created UTC");
        EnsureBoolean(service, inbox, "new_IsRead", "Is Read", false);
        EnsureDateTime(service, inbox, "new_ReadUtc", "Read UTC");
        EnsureLookup(service, inbox, "new_Contact", "Contact", "contact");
        EnsureString(service, inbox, "new_CampaignId", "Campaign ID", 36);
        EnsureString(service, inbox, "new_PushStatus", "Push Status", 20);
        EnsureInteger(service, inbox, "new_PushAcceptedCount", "Push Accepted Count");
        EnsureInteger(service, inbox, "new_PushFailedCount", "Push Failed Count");
        EnsureDateTime(service, inbox, "new_PushAttemptedUtc", "Push Attempted UTC");

        var campaign = EnsureEntity(service, "new_ServiceAppNotificationCampaign",
            "ServiceApp Notification Campaign", "ServiceApp Notification Campaigns");
        EnsureString(service, campaign, "new_Title", "Title", 120);
        EnsureString(service, campaign, "new_Message", "Message", 4000, multiline: true);
        EnsureString(service, campaign, "new_Language", "Language", 10);
        EnsureString(service, campaign, "new_DeepLink", "Deep Link", 500);
        EnsureString(service, campaign, "new_Audience", "Audience", 20);
        EnsureLookup(service, campaign, "new_Contact", "Contact", "contact");
        EnsureString(service, campaign, "new_Platform", "Platform", 20);
        EnsureString(service, campaign, "new_OsVersion", "Operating System Version", 30);
        EnsureDateTime(service, campaign, "new_ScheduledUtc", "Scheduled UTC");
        EnsureString(service, campaign, "new_AppVersion", "ServiceApp Version", 30);
        EnsureString(service, campaign, "new_SendStatus", "Send Status", 30);
        EnsureString(service, campaign, "new_CampaignId", "Campaign ID", 36);
        EnsureInteger(service, campaign, "new_TargetedContacts", "Targeted Contacts");
        EnsureInteger(service, campaign, "new_InboxRecordsCreated", "Inbox Records Created");
        EnsureInteger(service, campaign, "new_PushAccepted", "Push Accepted");
        EnsureInteger(service, campaign, "new_PushFailed", "Push Failed");
        EnsureDateTime(service, campaign, "new_SentUtc", "Sent UTC");

        var campaignContact = EnsureEntity(service, "new_ServiceAppNotificationCampaignContact",
            "ServiceApp Notification Campaign Contact", "ServiceApp Notification Campaign Contacts");
        EnsureLookup(service, campaignContact, "new_Campaign", "Campaign", campaign.LogicalName);
        EnsureLookup(service, campaignContact, "new_Contact", "Contact", "contact");

        _logger.LogInformation(
            "Dataverse notification schema is ready: {Inbox}, {Campaign}, {CampaignContact}.",
            inbox.LogicalName, campaign.LogicalName, campaignContact.LogicalName);
    }

    private EntityMetadata EnsureEntity(
        IOrganizationService service, string schemaName, string displayName, string collectionName)
    {
        var logicalName = schemaName.ToLowerInvariant();
        try
        {
            return RetrieveEntity(service, logicalName);
        }
        catch
        {
            service.Execute(new CreateEntityRequest
            {
                Entity = new EntityMetadata
                {
                    SchemaName = schemaName,
                    DisplayName = new Label(displayName, LabelLanguage),
                    DisplayCollectionName = new Label(collectionName, LabelLanguage),
                    OwnershipType = OwnershipTypes.UserOwned,
                    IsActivity = false
                },
                PrimaryAttribute = new StringAttributeMetadata
                {
                    SchemaName = "new_Name",
                    DisplayName = new Label("Name", LabelLanguage),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    MaxLength = 100,
                    Format = StringFormat.Text
                },
                HasActivities = false,
                HasNotes = false
            });
            return RetrieveEntity(service, logicalName);
        }
    }

    private static EntityMetadata RetrieveEntity(IOrganizationService service, string logicalName)
    {
        var response = (RetrieveEntityResponse)service.Execute(new RetrieveEntityRequest
        {
            LogicalName = logicalName,
            EntityFilters = EntityFilters.Entity | EntityFilters.Attributes,
            RetrieveAsIfPublished = true
        });
        return response.EntityMetadata;
    }

    private static HashSet<string> AttributeNames(EntityMetadata entity) =>
        (entity.Attributes ?? Array.Empty<AttributeMetadata>())
            .Where(a => !string.IsNullOrWhiteSpace(a.LogicalName))
            .Select(a => a.LogicalName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> GetAttributeNames(IOrganizationService service, EntityMetadata entity)
    {
        if (!_attributeCache.TryGetValue(entity.LogicalName, out var names))
        {
            names = AttributeNames(RetrieveEntity(service, entity.LogicalName));
            _attributeCache[entity.LogicalName] = names;
        }
        return names;
    }

    private void CreateAttribute(
        IOrganizationService service, EntityMetadata entity, AttributeMetadata attribute)
    {
        var names = GetAttributeNames(service, entity);
        var logicalName = attribute.SchemaName.ToLowerInvariant();
        if (names.Contains(logicalName)) return;

        service.Execute(new CreateAttributeRequest
        {
            EntityName = entity.LogicalName,
            Attribute = attribute
        });
        names.Add(logicalName);
    }

    private static AttributeRequiredLevelManagedProperty Optional =>
        new(AttributeRequiredLevel.None);

    private void EnsureString(
        IOrganizationService service, EntityMetadata entity, string schemaName,
        string label, int maxLength, bool multiline = false)
    {
        CreateAttribute(service, entity, new StringAttributeMetadata
        {
            SchemaName = schemaName,
            DisplayName = new Label(label, LabelLanguage),
            RequiredLevel = Optional,
            MaxLength = maxLength,
            Format = multiline ? StringFormat.TextArea : StringFormat.Text
        });
    }

    private void EnsureDateTime(
        IOrganizationService service, EntityMetadata entity, string schemaName, string label)
    {
        CreateAttribute(service, entity, new DateTimeAttributeMetadata
        {
            SchemaName = schemaName,
            DisplayName = new Label(label, LabelLanguage),
            RequiredLevel = Optional,
            Format = DateTimeFormat.DateAndTime
        });
    }

    private void EnsureBoolean(
        IOrganizationService service, EntityMetadata entity, string schemaName, string label, bool defaultValue)
    {
        CreateAttribute(service, entity, new BooleanAttributeMetadata
        {
            SchemaName = schemaName,
            DisplayName = new Label(label, LabelLanguage),
            RequiredLevel = Optional,
            DefaultValue = defaultValue,
            OptionSet = new BooleanOptionSetMetadata
            {
                TrueOption = new OptionMetadata(new Label("Yes", LabelLanguage), 1),
                FalseOption = new OptionMetadata(new Label("No", LabelLanguage), 0)
            }
        });
    }

    private void EnsureInteger(
        IOrganizationService service, EntityMetadata entity, string schemaName, string label)
    {
        CreateAttribute(service, entity, new IntegerAttributeMetadata
        {
            SchemaName = schemaName,
            DisplayName = new Label(label, LabelLanguage),
            RequiredLevel = Optional,
            MinValue = 0,
            MaxValue = 10000000
        });
    }

    private void EnsureLookup(
        IOrganizationService service, EntityMetadata entity, string schemaName,
        string label, string targetEntity)
    {
        var names = GetAttributeNames(service, entity);
        var logicalName = schemaName.ToLowerInvariant();
        if (names.Contains(logicalName)) return;

        // Dataverse does not allow LookupAttributeMetadata through CreateAttributeRequest.
        // A lookup must be created as a one-to-many relationship.
        service.Execute(new CreateOneToManyRequest
        {
            OneToManyRelationship = new OneToManyRelationshipMetadata
            {
                SchemaName = $"{entity.SchemaName}_{schemaName}_{targetEntity}",
                ReferencedEntity = targetEntity,
                ReferencingEntity = entity.LogicalName,
                AssociatedMenuConfiguration = new AssociatedMenuConfiguration
                {
                    Behavior = AssociatedMenuBehavior.UseCollectionName,
                    Group = AssociatedMenuGroup.Details,
                    Label = new Label($"{label}s", LabelLanguage),
                    Order = 10000
                },
                CascadeConfiguration = new CascadeConfiguration
                {
                    Assign = CascadeType.NoCascade,
                    Delete = CascadeType.RemoveLink,
                    Merge = CascadeType.NoCascade,
                    Reparent = CascadeType.NoCascade,
                    Share = CascadeType.NoCascade,
                    Unshare = CascadeType.NoCascade
                }
            },
            Lookup = new LookupAttributeMetadata
            {
                SchemaName = schemaName,
                DisplayName = new Label(label, LabelLanguage),
                RequiredLevel = Optional
            }
        });
        names.Add(logicalName);
    }

    private void VerifyExistingContactFields(IOrganizationService service)
    {
        var contact = RetrieveEntity(service, "contact");
        var names = AttributeNames(contact);
        foreach (var logicalName in new[] { "new_mobileos", "new_osversion", "new_serviceappversion" })
        {
            if (!names.Contains(logicalName))
                _logger.LogWarning(
                    "Existing Contact field {Field} was not found. Push audience filtering for this field remains disabled until its real CRM logical name is mapped.",
                    logicalName);
        }
    }
}
