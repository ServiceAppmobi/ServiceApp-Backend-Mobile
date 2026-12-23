# ServiceApp CRM-managed notifications

## Scope and current API implementation

The Mobile API branch adds:
- authenticated per-contact inbox retrieval: `GET /api/NotificationInbox/GetInbox?page=1&pageSize=30`
- authenticated read receipt: `POST /api/NotificationInbox/MarkRead?notificationId={guid}`
- server-to-server campaign creation: `POST /api/NotificationInbox/CreateCampaign`

Inbox records are stored in Dynamics 365/Dataverse and remain available when the mobile app is offline. The campaign endpoint creates one inbox record for each eligible registered contact. Push transport is a separate delivery stage and must not be reported as delivered merely because an inbox record exists.

## Dataverse schema required

Create a custom table with logical name `new_serviceappnotification` (primary name column `new_name`) and these columns:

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
| `new_campaignid` | Text (36) | No |

The existing device registration table is `new_urzadzenia`; this API reads its active rows where `statuscode=1`, using `new_kontakt` and `new_systemoperacyjny`. Platform option values follow the existing app contract: iOS `100000000`, Android `100000001`.

## CRM send action

Use a model-driven app command/form or a Dataverse-triggered cloud flow. A server-side Power Automate flow should:
1. Be triggered when an administrator submits a notification campaign record.
2. Validate that the caller is an authorized CRM user and that the campaign is approved for sending.
3. Call `POST /api/NotificationInbox/CreateCampaign` on the existing ServiceApp Mobile API.
4. Send header `X-ServiceApp-Notification-Key` from a secure Power Automate environment variable/connection. Never put this key in JavaScript web resources, CRM form fields, mobile binaries, or source control.
5. Send JSON with `title`, `message`, `language`, `deepLink`, `audience` (`all`, `contact`, or `contacts`), optional `contactId` / `contactIds`, and `platform` (`all`, `Android`, `iOS`).
6. Save the returned campaign ID and counts to the CRM campaign record for audit.

Example request:
```json
{
  "title": "ServiceApp update",
  "message": "A new update is available.",
  "language": "all",
  "deepLink": "",
  "audience": "all",
  "platform": "all"
}
```

## Required server configuration

Set `NotificationAdmin:ApiKey` as a secret in the existing ECS task secret/configuration. Do not commit the value. The global `Api-Key` filter remains in force when `AppSettings:ValidateApiKey=true`; the server-side flow must also supply the existing `Api-Key` header if that setting is enabled.

## Important implementation boundary

This branch currently implements durable inbox persistence and recipient fan-out. It does not claim FCM/APNs push delivery, CRM table creation, CRM form/command creation, or production deployment. Push delivery needs configured provider credentials and end-to-end testing against real device tokens. Do not deploy until the Dataverse table exists and the API build/tests pass.
