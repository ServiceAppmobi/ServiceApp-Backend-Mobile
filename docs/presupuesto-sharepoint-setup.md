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
