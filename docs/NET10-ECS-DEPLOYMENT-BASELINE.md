# ServiceApp .NET 10 ECS deployment baseline

Verified: 2026-12-27 (read-only AWS and GitHub inspection)

## Mandatory deployment target

All backend deployments for the mobile API must target the existing .NET 10 service on AWS ECS/Fargate in `eu-west-2`. Do not deploy this API through Elastic Beanstalk, do not create a second ECS service, and do not switch traffic to another backend without explicit approval.

## Current live routing and runtime

- ECS cluster: `default`
- ECS service: `serviceapp-net10-mobile-api-parallel`
- ECS service state: `ACTIVE`, desired/running tasks: `1/1`
- Task definition: `serviceapp-net10-mobile-api:39`
- Running image: `serviceapp-mobile-api:c486aa93e537edb9f101a4f857b9a6b222ea2eb7`
- Image source commit is present on repository `main`.
- Region/compute: `eu-west-2`, Fargate, Linux x86_64, container port `5000`
- Target group: `serviceapp-net10-api-ip`; registered target reported healthy.
- HTTPS ALB host-header rule: `api.serviceapp.mobi` forwards to `serviceapp-net10-api-ip`.
- Both mobile repositories currently configure `https://api.serviceapp.mobi` as the production API host.
- Target-group health check is intentionally `GET /Token` with expected HTTP status `405`; do not change it to a generic 200 check without verifying the application contract.

## Configuration observations

- The current ECS task definition injects the existing SQL, CRM, Gemini, Twilio, Firebase, APNs, Stripe and SharePoint secret references (verified by secret reference names only; secret values were not read).
- Task definition revision 39 has no container-level health check; the existing target-group health check remains `GET /Token` expecting `405`.
- The current deployed `main` Presupuesto controller contains payment-intent create/confirm/cancel routes; it does not contain the SharePoint document upload/list controller.
- Do not expose secret values in logs, pull requests, or documentation.

## Branch and deployment gate

The broad draft PR `ServiceApp-Backend-Mobile#6` is not currently mergeable. Its head is materially ahead of and behind `main` (465 ahead / 18 behind at verification) and GitHub reports a merge conflict. It must not be merged or deployed wholesale. Port and test narrowly scoped changes from it onto a clean branch based on current `main`, then build the .NET 10 container and verify the exact ECR image before any ECS rollout.

Before a production rollout:
1. Confirm the commit and immutable ECR image tag.
2. Build and run the .NET 10 test suite.
3. Register a task definition revision derived from the existing ECS task definition, preserving existing secret references, IAM, networking, logging and health-check behavior.
4. Verify the new task starts and passes runtime checks.
5. Update only the existing ECS service after review; confirm deployment completion and healthy target.
6. Do not change Stripe configuration/payment flows, signing keys, iOS/Android clients, DNS, or other services unless separately approved.

This document records the verified deployment destination; it does not authorize a deployment or any production configuration change.

## AI Receptionist integration gates (verified 2026-12-27)

- The deployed ECS task definition revision 39 has no Google Calendar/OAuth secret references. Read-only discovery of Secrets Manager names and SSM parameter names found no Google/Calendar/OAuth entries. No secret values were read. The controller therefore returns HTTP 503 for Google Calendar OAuth; do not mark appointment requests as confirmed.
- KMS aliases in the account are AWS-managed service aliases; no dedicated application key alias for a shared OAuth token key ring was identified. Do not persist Google refresh tokens until an approved durable encrypted storage/key strategy is available.
- WhatsApp outbound delivery is not implemented in the current Receptionist backend branch. The business-level preference is not recipient consent. Any future sender must check separately recorded recipient opt-in and verified sender configuration before delivery.
- No Google/WhatsApp credentials were added to ECS, no new infrastructure was created, and no production configuration was changed during this inspection.
## Mobile API parity release gate (verified 2026-12-27; read-only source audit)

Both mobile clients use https://api.serviceapp.mobi as their production API host. The host-header rule routes that hostname to the existing .NET 10 ECS service. The current backend base controller uses the conventional route pattern /api/[controller]/[action]/{id?}; the controller/action inventory was compared with the iOS endpoint declarations and active call sites.

The following iOS flows call endpoints for which no matching controller action or explicit route was found in the backend branch under review:

| Missing API route | iOS call site / feature |
|---|---|
| POST /api/Account/AppleLogin | AppleIDSignIn.swift — Apple sign-in |
| POST /api/Payment/verify-promotion-payment | PromoteCoordinator.swift — promotion payment verification |
| POST /api/Provider/AcceptanceCheckout | PaymentHelper.swift — paid order acceptance |
| POST /api/Provider/VerifyAcceptance | PaymentHelper.swift, PixPaymentViewController.swift |
| POST /api/Provider/CancelAcceptance | PaymentHelper.swift — cancel acceptance payment |
| POST /api/PixPayment/AcceptancePix | PixPaymentViewController.swift — PIX acceptance payment; no PixPaymentController exists |
| GET /api/Provider/Arrival/Orders | ArrivalTrackingManager.swift — arrival/geofence tracking |
| GET /api/Service/GetOpenRequestsMap | DynamicMapViewController.swift, ArrivalTrackingManager.swift |
| PUT /api/Account/service-area | PromoteDistanceSettingsViewController.swift, ServiceThemeRedesign.swift |

Two additional endpoints are declared in iOS constants but no active call site was found in the source search: /api/Payment/promotion-quote and /api/Service/RegisterService. They should be checked against the intended product flows before being treated as required.

The audit did confirm the new backend has the token issuance route POST /api/Account/Token in TokenController, the Authentication/IsTokenValid action, and several other account, provider, client, service, notification, payment and Presupuesto actions. This does not establish full mobile API parity.

**Release blocker:** do not describe the new API as a complete replacement for the legacy mobile WebService, and do not shut down the legacy runtime or change routing, until each required route above is implemented with its original request/response and authorization contract, covered by automated contract tests, and verified against the deployed .NET 10 API. The old WebService must not be used as a new runtime dependency. This audit changed source documentation only; it did not modify AWS, DNS, ALB, Stripe, Twilio, or production traffic.
### Port status update — clean parity PR #40 (2026-12-27)

The missing route implementations listed above have now been ported from the existing draft parity work onto a clean branch based on current main: PR #40, https://github.com/ServiceAppmobi/ServiceApp-Backend-Mobile/pull/40. The port covers Apple login, service-area GET/PUT, acceptance card/PIX payment routes, promotion campaign payment routes, arrival orders/location persistence, and the open-request map. It also removes the obsolete Braintree checkout controller/package and keeps Stripe as the payment integration.

PR #40 is Draft. Its own .NET 10 build/test CI must pass before these routes can be considered source-verified on the clean branch. The mobile File Manager routes and contact-specific SharePoint service have since also been added to PR #40. Runtime Graph credentials, site/drive permissions and live document operations remain to be verified; Portal Zarządcy documents remain CRM-managed. No production service, secrets, database schema, Stripe account resources, or traffic routing has changed.
### Source parity CI result — PR #40 (2026-12-27)

PR #40 now contains the ported mobile routes, repositories, contact-specific SharePoint document API, and compatibility tests. Its clean branch passed all three workflows: .NET 10 API CI, .NET 10 mobile API pull request validation, and CRM notification feature build. The API CI test stage reports 36 passed, 0 failed, 0 skipped. The PR remains Draft/Open and has not been merged or deployed.

Source-level route parity is therefore verified for the audited mobile flows on PR #40. Production readiness is still unverified: Apple audience configuration, CRM field/table availability, SharePoint Graph credentials and permissions, Stripe runtime account/configuration, SQL arrival-state connectivity, and end-to-end mobile smoke tests must be confirmed before legacy WebService shutdown or production routing changes. The physical-device tests remain the user's final step.
### Android client coordination — PR #89 (2026-12-27)

Android PR #89 was updated to remove the legacy service-area write fallback and to normalize the Bearer token used by arrival-order sync and location uploads. A unit test covers token-prefix normalization. The arrival geofence feature flag remains false until the backend routes in PR #40 are merged, deployed, and authenticated smoke tests pass. The previous Android CI head passed, but GitHub has not produced a new workflow run for the latest Android commits; those latest commits are not yet CI-verified. No background location tracking or physical-device testing was performed.
### Android Retrofit route parity check — 2026-12-27

Read-only route inventory of Android UnauthorizedApi, ProfileApi, OrderServiceApi, ProviderOrdersApi and NotificationApi was compared with the clean backend parity branch. The current Android calls for registration, dictionaries, profile updates, service requests, provider order lists/details, Stripe card setup/payment methods, order acceptance card/PIX, device registration, notification inbox, and community membership have corresponding controller actions on PR #40. Android's current My Services map uses service-order coordinates returned by the existing order APIs; it does not call the iOS GetOpenRequestsMap route. Arrival/geofence routes are now present in PR #40, but Android deliberately keeps its geofence feature flag disabled until deployment.

Android PR #89 additionally removed the legacy service-area write fallback and corrected the Bearer prefix on direct geofence HTTP requests. The last Android CI success is for the prior head; no CI result is available yet for the latest Android commits.
### Existing ECS secret-reference check — read-only (2026-12-27)

Described the existing ECS service serviceapp-net10-mobile-api-parallel and task definition revision 39 in eu-west-2. It remains ACTIVE with desiredCount=1 and runningCount=1. The container definition includes secret references (names only; no values read) for ConnectionStrings__DefaultConnection, ConnectionStrings__CrmConnection, SharePoint__TenantId, SharePoint__ClientId, SharePoint__ClientSecret, SharePoint__DriveId, AppSettings__StripeSecretKey, AppSettings__StripeWebhookSecret, Stripe_Account, Push__FirebaseServiceAccountJson and the existing Twilio/Gemini/notification keys.

This confirms the required configuration references are wired into the existing task definition for the SQL arrival-state repository, CRM access, contact-specific SharePoint service and Stripe integration. It does not prove that the SQL table exists, the secret values are valid, SharePoint app permissions are sufficient, or that the Stripe secret targets the intended live account. No secret values were accessed and no AWS resource was changed.
### AI Receptionist Stripe live-catalog audit — 2026-12-27

Read-only audit was completed against the live SERVICEAPP S.L. Stripe account. Backend `ReceptionistStore.cs` contains 261 plan entries and 252 unique configured Price IDs. All 252 unique IDs were individually/collectively confirmed to exist, be active, and be monthly recurring. Currency and unit amounts match the backend plan table. The 219 newer metadata-tagged prices (73 country sets × Starter/Pro/Scale) have matching active Products; all 219 product records match their Price country/family metadata. The other 33 legacy Price IDs were retrieved individually; all 33 are active monthly recurring prices, and all 33 related Product records are active with names matching their configured market/tier. Legacy Products have empty metadata, so those entries depend on explicit IDs in code.

Additional live Stripe catalogue items were found that are not referenced by the current backend plan table: 132 additional active monthly Receptionist Prices and 132 active Products. They comprise 41 additional complete three-tier country sets, two incomplete sets (LC has Scale only; RU has Starter and Pro but no Scale), and newer duplicate US/UY sets while the backend still references older US/UY IDs. These are not automatically enabled in the application. This is an integration-coverage decision, not a missing or inactive Stripe object.

Tax settings are ACTIVE and specify default `tax_behavior=exclusive`. All 219 metadata-tagged Prices are explicitly exclusive. Of the 33 legacy Prices, 6 are exclusive and 27 are `unspecified`; they inherit the account's exclusive default. The account has active Spain OSS and IOSS registrations and one expired Spain registration; this read-only check is not a tax-compliance determination.

No Stripe Products, Prices, tax settings, registrations, or account resources were changed. Do not activate the 41 additional markets or replace the legacy US/UY IDs without an explicit product/pricing decision.
