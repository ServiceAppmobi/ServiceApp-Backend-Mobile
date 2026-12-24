# ServiceApp CRM-managed notifications

## Scope and current API implementation

The Mobile API branch adds:
- authenticated per-contact inbox retrieval: `GET /api/NotificationInbox/GetInbox?page=1&pageSize=30`
- authenticated read receipt: `POST /api/NotificationInbox/MarkRead?notificationId={guid}`
- server-to-server campaign creation: `POST /api/NotificationInbox/CreateCampaign`

Inbox records are stored in Dynamics 365/Dataverse and remain available when the mobile app is offline. The campaign endpoint creates one inbox record for each eligible registered contact. Push transport is a separate delivery stage and must not be reported as delivered merely because an inbox record exists.

## Dataverse schema provisioning

The backend now provisions the three required Dataverse tables and missing columns idempotently at startup, using the existing `ConnectionStrings:CrmConnection` identity. It checks the existing Contact table but never creates duplicate Contact fields. If the CRM identity lacks metadata/table-create privileges, startup logs the exact provisioning failure and the inbox/campaign endpoints remain unavailable; grant the existing integration identity the required Dataverse customisation privileges rather than creating a second CRM app registration.

The following schema is the expected contract and remains the manual fallback/reference. The inbox table has logical name `new_serviceappnotification` (primary name column `new_name`) and these columns:

| Logical name | Type | Required |
|---|---|---|
| `new_title` | Text (120) | Yes |
| `new_message` | Multiline text (4000) | Yes |
| `new_language` | Text (10) | No |
| `new_deeplink` | Text (500) | No |
| `new_createdutc` | Date and time | Yes |
| `new_isread` | Yes/No, default No | Yes |
| `new_readutc` | Date and time | No |
| `new_contact` | Lookup to Contact | Yes |
| `new_campaignid` | Text (36) | No; stable campaign correlation ID |
| `new_pushstatus` | Text (20) | Yes; Pending / Accepted / Failed / NoDevices |
| `new_pushacceptedcount` | Whole number | Yes; default 0 |
| `new_pushfailedcount` | Whole number | Yes; default 0 |
| `new_pushattemptedutc` | Date and time | No |

The existing device registration table is `new_urzadzenia`; this API reads its active rows where `statuscode=1`, using `new_kontakt` and `new_systemoperacyjny`. Platform option values follow the existing app contract: iOS `100000000`, Android `100000001`.

## CRM campaign table

Create a second Dataverse table, logical name `new_serviceappnotificationcampaign`, with primary name `new_name`. It is the administrator-facing record that starts the server-side flow.

| Logical name | Type | Purpose |
|---|---|---|
| `new_title` | Text (120) | Notification title |
| `new_message` | Multiline text (4000) | Message body |
| `new_language` | Text (10) | Language or `all` |
| `new_deeplink` | Text (500) | Optional in-app destination |
| `new_audience` | Choice | All registered / one contact / selected contacts |
| `new_contact` | Lookup to Contact | Used for one-contact campaigns |
| `new_platform` | Choice | All / Android / iOS |
| `new_osversion` | Text (30) | Optional exact OS-version filter |
| `new_scheduledutc` | Date and time | Optional scheduled send time |
| `new_appversion` | Text (30) | Optional exact ServiceApp-version filter |
| `new_sendstatus` | Choice | Draft / Approved / Processing / Sent / Failed |
| `new_campaignid` | Text (36) | Correlation ID returned by the API |
| `new_targetedcontacts` | Whole number | Number of contacts targeted |
| `new_inboxrecordscreated` | Whole number | Persistent inbox records created |
| `new_pushaccepted` | Whole number | Pushes accepted by FCM/APNs |
| `new_pushfailed` | Whole number | Push attempts not accepted |
| `new_sentutc` | Date and time | Submission timestamp |

For the **selected contacts** audience, create a child table `new_serviceappnotificationcampaigncontact` with:
- `new_name` — primary name (text).
- `new_campaign` — lookup to `new_serviceappnotificationcampaign`.
- `new_contact` — lookup to Contact.

The CRM form uses a subgrid to add recipients. The cloud flow queries the child rows for the campaign and sends the distinct Contact IDs in `contactIds`. For the single-contact option, use the campaign's `new_contact` lookup and send `contactId`.

The cloud flow should trigger only when an authorized administrator changes a record to Approved or Scheduled. For Scheduled records, use a server-side **Delay until** action with `new_scheduledutc`; do not call the API before that time. At the due time, change status to Processing, map the campaign fields to the API request, then write the response counts and campaign ID back to this campaign record and set Sent or Failed. For selected-contact audiences, the flow must pass the selected contact GUIDs in `contactIds`. For one contact, pass `contactId`.

## CRM send action

Use a model-driven app command/form or a Dataverse-triggered cloud flow. A server-side Power Automate flow should:
1. Be triggered when an administrator submits a notification campaign record.
2. Validate that the caller is an authorized CRM user and that the campaign is approved for sending.
3. Call `POST /api/NotificationInbox/CreateCampaign` on the existing ServiceApp Mobile API.
4. Send header `X-ServiceApp-Notification-Key` from a secure Power Automate environment variable/connection. Never put this key in JavaScript web resources, CRM form fields, mobile binaries, or source control.
5. Send JSON with `campaignId` (the campaign Dataverse row GUID, used for idempotent retries), `title`, `message`, `language`, `deepLink`, `audience` (`all`, `contact`, or `contacts`), optional `contactId` / `contactIds`, and `platform` (`all`, `Android`, `iOS`), optional exact-match `operatingSystemVersion` and `serviceAppVersion` filters.
6. Save the returned campaign ID and counts to the CRM campaign record for audit.

Example request:
```json
{
  "campaignId": "00000000-0000-0000-0000-000000000001",\n  "title": "ServiceApp update",
  "message": "A new update is available.",
  "language": "all",
  "deepLink": "",
  "audience": "all",
  "platform": "all",\n  "operatingSystemVersion": "",\n  "serviceAppVersion": ""
}
```

## Existing CRM contact field mapping

The mobile clients already send `operatingSystemVersion` and `serviceAppVersion` during device registration. The API writes these values to the existing Contact fields using configurable logical-name mappings; it does not create duplicate fields. Configure the exact logical names for the existing CRM fields labelled **OS**, **OS Version**, and **ServiceApp Version**:

- `NotificationAudience:OperatingSystemField` = `new_mobileos`
- `NotificationAudience:OperatingSystemVersionField` = `new_osversion`
- `NotificationAudience:ServiceAppVersionField` = `new_serviceappversion`

The API uses the existing device registration table for registered-device/platform targeting. During every active device registration or refresh, it also writes the device metadata to the existing Contact fields: `new_mobileos` (Android/iOS), `new_osversion`, and `new_serviceappversion`. Optional exact-match filters `operatingSystemVersion` and `serviceAppVersion` are applied to the configured Contact fields.

## Required server secrets/configuration

Set the following in the existing ECS task secret/configuration; never commit values:

- `NotificationAdmin:ApiKey` — server-to-server key used by the CRM flow.
- `Push:FirebaseServiceAccountJson` — Firebase service-account JSON for Android FCM.
- `Push:ApnsTeamId`, `Push:ApnsKeyId`, `Push:ApnsBundleId`, `Push:ApnsPrivateKeyPem` — Apple APNs token-auth credentials for iOS.
- `Push:ApnsUseSandbox` — `true` only for development/sandbox APNs tokens; `false` for production tokens.
- The three `NotificationAudience:*Field` settings listed above, using the exact logical names from the existing CRM contact fields.

The global `Api-Key` filter remains in force when `AppSettings:ValidateApiKey=true`; the server-side flow must also supply the existing `Api-Key` header if that setting is enabled.

The API uses the CRM campaign row GUID as an idempotency key. Existing recipient rows are not duplicated on retries; Failed push records are retried, while Accepted and NoDevices records are not sent again. The push dispatcher reports provider acceptance, not delivery to or display on a handset. Device delivery/read receipts require client-side inbox integration and end-to-end tests.

## Remaining integration and deployment gates

This branch adds the CRM-backed inbox API, campaign fan-out, FCM/APNs dispatch code, idempotent Dataverse schema provisioning, and a secure server-to-server campaign endpoint. The companion Android and iOS notification-inbox changes are tracked in PR #54 in each mobile repository. The existing ECS task now has the Firebase and APNs provider credentials wired in.

Still required before CRM campaign sending can be enabled:
- Configure the three `NotificationAudience` mappings in ECS to the verified existing Contact fields.
- Set `NotificationAdmin:ApiKey` in the ECS secret store and store the matching value in a secured Power Automate environment variable/connection.
- Create the administrator-facing CRM campaign form/command and the Power Automate approval/scheduling flow described above.
- Verify that the existing CRM integration identity can create/read the three notification tables; the startup provisioner logs success or the permission failure.
- Complete end-to-end FCM/APNs tests with real registered device tokens and verify CRM reporting.

The mobile inbox endpoints can be built and deployed before the campaign flow is ready, but do not expose campaign sending or mark end-to-end CRM notifications as complete until the secure flow and real-device delivery checks pass.
