# Presupuesto SharePoint archive configuration

The archive endpoints use application-only Microsoft Graph authentication. Configure these values in the .NET 10 service environment (AWS secret/environment configuration); never commit credentials:

- `SharePoint:TenantId`: Microsoft Entra tenant ID
- `SharePoint:ClientId`: app registration client ID
- `SharePoint:ClientSecret`: app registration secret
- `SharePoint:DriveId`: target SharePoint document-library drive ID
- Existing Stripe secret configuration: `AppSettings:StripeSecretKey` or `Stripe:SecretKey`

The Entra app registration needs application permission to write/read files in the selected library (prefer `Sites.Selected` with an explicit grant to the target site; otherwise use the tenant-approved least-privilege Graph application permission). Grant admin consent. The configured drive must be the intended CRM/SharePoint document library.

Each provider's folder is keyed by the authenticated Dynamics CRM contact GUID. The API does not accept a client-supplied owner ID. A Dynamics annotation with subject prefix `SERVICEAPP_PRESUPUESTO|` is linked to that same contact and stores the archive metadata. The All Quotes query requires both that owner link and the source prefix, so unrelated CRM/SharePoint documents are excluded.

Before enabling the feature in an environment, validate the app-only Graph grant, drive ID, Dataverse annotation create/read permissions, Stripe metadata owner mapping, and PDF open/share on both mobile platforms. No production settings or deployment are changed by this PR.


## Required folder layout

The configured document-library drive must contain (or allow the application to create) a root folder named `Contact`. The archive service creates one child folder per authenticated CRM contact GUID and stores PDFs at:

`Contact/{contact-guid}/Presupuesto-{document-number}-{archive-guid}.pdf`

The application creates the `Contact` folder if it is absent, then creates the provider folder beneath it. Existing folders are treated as an idempotent success (Graph HTTP 409 conflict). Do not configure the drive to point at the `Contact` folder itself; configure the drive ID for the document library root.

## Dataverse connection preflight

The service uses the existing `ConnectionStrings:CrmConnection` setting through `Microsoft.PowerPlatform.Dataverse.Client.ServiceClient`. The setting must be supplied by the deployment environment/secret store and must not be committed to this repository. Before enabling the archive endpoints, verify that this identity can:

- read the authenticated provider's `contact` record;
- create and read `annotation` records;
- set `annotation.objectid` to an `EntityReference("contact", contactId)`;
- create/read the required note fields (`subject`, `notetext`, `filename`, `mimetype`, and `documentbody`).

A successful SharePoint Graph connection does not prove Dataverse access. Run an isolated test against a designated test contact and delete the test annotation and file afterwards. Do not use a production provider's real customer documents as test data.

## ECS Secrets Manager field names

For the ECS task definition, expose the following JSON fields as individual environment secrets (double underscores are the .NET configuration separator):

- `SharePoint__TenantId`
- `SharePoint__ClientId`
- `SharePoint__ClientSecret`
- `SharePoint__DriveId`
- `ConnectionStrings__CrmConnection`
- `AppSettings__StripeSecretKey` (used to verify the existing PaymentIntent; this endpoint does not create a second payment)

These are additional requirements for the SharePoint archive path. The current parallel ECS task definition does not yet reference them. Do not map unrelated values such as the SQL connection string, Stripe webhook signing secret, or Stripe account identifier into these fields. Add only the matching active credentials to the existing Secrets Manager JSON object, then add matching ECS secret references. Never put credential values in source control or chat.
