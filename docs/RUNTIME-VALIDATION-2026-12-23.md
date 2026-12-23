# .NET 10 runtime validation — 2026-12-23

## Results

### Automated build and tests — PASS

Validated PR head `63e0269f83bfaf1d2a94b69b620927b775db77c4`:

- GitHub Actions push run 773: .NET 10 Release build PASS, 0 warnings, 0 errors; 36/36 tests PASS.
- GitHub Actions pull_request run 774: .NET 10 Release build PASS, 0 warnings, 0 errors; 36/36 tests PASS.

### Isolated ECS startup smoke test — PASS (limited scope)

A one-off Fargate task was launched with temporary task-definition revision 13, using the existing ECS task settings and Firebase service-account secret mapping. It was not attached to a load balancer and received no production traffic.

- Task reached `RUNNING`.
- Container logs confirmed `Application started`, `Now listening on http://[::]:5000`, and Production hosting environment.
- ECS successfully resolved the configured Secrets Manager references, including Firebase service-account JSON.
- Braintree environment variable was omitted from this temporary task definition.
- The one-off task was stopped after the smoke test and task-definition revision 13 was deregistered.
- The running ECS service was verified unchanged: still task-definition revision 10, desired/running count 1/1.

This test proves that the **existing ECR image** starts in Fargate with the current secret mappings. It does **not** prove that the PR head code starts or that SQL, CRM, SharePoint, Stripe, Firebase delivery, SMS, Apple/Google, or Gemini/Twilio live integrations work.

### Configuration and network checks — PARTIAL PASS

- RDS SQL Server instance `izarzadcaprod2` is available.
- Both SQL connection strings in Secrets Manager point to the existing `izarzadcaprod2` database and contain username/password fields. Secret values were not logged.
- RDS security group allows TCP 1433 from the parallel API ECS security group.
- CRM connection setting is present and has a Dynamics CRM endpoint shape.
- SharePoint app-only settings are present.
- Firebase service-account JSON parses and identifies project `service-app-d0fbe`; the private-key field and service-account email are present.
- Twilio and Gemini configuration keys are present.

These are configuration/network-policy checks, not successful authenticated calls to the external systems.

## Blocking items before runtime PASS for the PR build

1. **Build/publish the PR head container image.** The current ECR image used by ECS is tagged `300e41bffb7b0f99a9ffee423cf3003de7ce3283`. That commit is not the PR head. GitHub compare reports the PR branch and image commit have diverged (437 commits ahead and 283 behind from their merge base). The .NET CI workflow only restores/builds/tests; it does not build/push the Dockerfile image.
2. **CI-to-ECR authorization is not configured for this repository.** The only discovered GitHub OIDC role is scoped to the separate `ServiceApp-Backend` repository and an Elastic Beanstalk production deployment; its policy does not grant ECR push. It must not be reused or widened for this mobile API workflow. A dedicated least-privilege GitHub OIDC role for this repository, restricted to the PR validation branch and ECR repository `serviceapp-mobile-api`, is required to publish an immutable test image.
3. Once the PR image exists, run an isolated task from that exact image and validate application startup plus safe, read-only SQL connectivity.
4. CRM read/write must be tested only against a dedicated synthetic contact and reversible/test data.
5. SharePoint Graph app-only token, configured drive-to-CRM-site match, and category folder isolation need authenticated runtime tests. Do not write to real contact folders until the exact CRM mapping is proven.
6. Stripe acceptance, promotion, PIX and webhook require test-mode credentials. The current task definition references live Stripe credentials; do not invoke payment operations with them.
7. Firebase send, SMS send, Apple/Google token verification, and Gemini/Twilio conversation/transcript/recording flows need safe test identities and controlled test endpoints. Do not send live customer notifications or create charges.

## Production boundary preserved

- No ECS service update, deployment, traffic/DNS switch, or ALB target change.
- No changes to the existing WebService, iOS app, production Stripe backend, or production CRM/SharePoint records.
- No new database or backend.
- No Render or Canadian infrastructure.

## Conclusion

The source-level .NET 10 build and all 36 automated tests are PASS. The isolated Fargate startup smoke test for the existing image is PASS. The full PR-head runtime and external integration suite remain **NOT YET PASS** until the exact PR image can be published to ECR and exercised in the isolated task with test-safe integration credentials.


## Follow-up validation — PR head 4c854e08d8e1c985d452edf063bfb1359bde8432

A dedicated GitHub OIDC role was created for this repository and branch, restricted to publishing to the single `serviceapp-mobile-api` ECR repository. After adding the narrowly scoped `ecr:BatchGetImage` permission required by the registry push, the commit-SHA-tagged PR image was published.

An isolated Fargate task was launched from that exact PR-head image using temporary task-definition revision 14. It reached `RUNNING`; CloudWatch logs confirmed the ASP.NET application started and listened on port 5000. The task was stopped and revision 14 deregistered. The existing ECS service remained on revision 10 with desired/running count 1/1 and its completed deployment unchanged. No production service update or traffic switch occurred.

### Additional read-only integration preflight

- Both configured SQL connection strings are present, have credentials, and target `izarzadcaprod2`. RDS is available and the ECS security group has TCP 1433 ingress. **An authenticated SQL query from the PR task has not yet been executed; SQL is not marked PASS.**
- Dynamics CRM connection configuration is present and has the expected CRM endpoint/client-secret shape. **No authenticated Dataverse read/write has been performed; CRM is not marked PASS.**
- The connected SharePoint site `https://manageronline.sharepoint.com/sites/PropertiesPlatform2` exposes 34 drives, including `Documents`. The app's configured `SharePoint__DriveId` does not match any of those 34 drives. This means the app-only Graph drive-to-CRM-site relationship is currently unverified and the configured drive fails the site membership preflight. Do not create folders or change the existing secret until the authoritative CRM `sharepointsite.absoluteurl` and matching drive are established.
- The configured Stripe secret is an `rk_live_` restricted live key, and the connected Stripe account available in this session is live-mode only. No test-mode key/account is available here. No payment, promotion, PIX or webhook mutation was attempted; Stripe integration tests are BLOCKED pending a dedicated sandbox/test account and keys.
- Firebase service-account JSON is present and parses for project `service-app-d0fbe`. No synthetic FCM registration token is available, so no push was sent and delivery is not PASS.
- Apple validator code checks Apple JWKS signature, issuer, configured audience and token lifetime; Google login code checks tokeninfo issuer, audience, expiry and verified email. CI compatibility tests do not substitute for real provider-issued tokens. No real Apple or Google identity token was available for end-to-end validation.
- Twilio and Gemini credentials are configured. No SMS was sent because no approved test recipient was supplied. The Gemini/Twilio bridge captures call transcription and archives a TXT transcript to the AI Receptionist category when the CRM contact can be resolved. The current bridge does not create or fetch an audio recording. Recording remains unimplemented and must not be enabled without explicit caller-consent and retention requirements.

### Final status of requested runtime gates

1. SQL authenticated query — NOT PASS (configuration/network preflight only).
2. Dynamics CRM synthetic read/write — NOT PASS (credentials configured; no test contact transaction).
3. SharePoint app-only Graph and category isolation — BLOCKED (configured drive ID does not match any drive on the connected CRM site; no writes performed).
4. Stripe test-mode acceptance/promotion/PIX/webhook — BLOCKED (only live key/account available; no live operations attempted).
5. Firebase notification delivery — NOT PASS (service account valid; no synthetic device token).
6. Apple/Google real token validation — NOT PASS (implementation and CI tests exist; no real provider-issued tokens).
7. SMS and Gemini/Twilio E2E — NOT PASS (credentials present; no approved test recipient/call; audio recording not implemented).

No production payments, customer SMS/push messages, CRM contact writes, SharePoint file/folder writes, backend deployments, iOS changes, or ECS service updates were performed.


## Authenticated isolated integration probe — 2026-12-23

A separate .NET 10 console probe was added under `tests/ServiceApp.Runtime.IntegrationProbe/`. Its container is published by `.github/workflows/net10-integration-probe.yml` to the existing mobile API ECR repository with a commit-specific `-integration-probe` tag. The probe runs only as a one-off Fargate task; it is not part of the production API image or ECS service.

The latest probe image for commit `ab04fe57b904e6bcd9a47d1cb1e4d47b408f31d0` was run as ECS task-definition revision 6. The container exited with code 0 after emitting the result document to CloudWatch Logs.

### Authenticated read-only results

- `ConnectionStrings__DefaultConnection`: **PASS** — authenticated SQL connection and `SELECT DB_NAME()` succeeded against `izarzadcaprod2`.
- `ConnectionStrings__ServiceApp`: **PASS** — authenticated SQL connection and `SELECT DB_NAME()` succeeded against `izarzadcaprod2`.
- Firebase service account: **PASS** — signed service-account assertion exchanged successfully for a Firebase Messaging OAuth access token for project `service-app-d0fbe`. No FCM message was sent because no synthetic device registration token is available.
- Twilio: **PASS** — authenticated read-only account metadata request succeeded. No SMS or call was initiated.
- Gemini: **PASS** — API-key authentication and model-list request succeeded; 50 models were returned. No live voice session was opened.
- Apple: **PASS (JWKS endpoint only)** — Apple public signing-key endpoint responded and returned 3 keys. No user identity token was available, so token signature/audience validation was not an end-to-end PASS.

### Confirmed integration failures / external prerequisites

- Dynamics Dataverse: **FAIL** — both the .NET Dataverse client and a direct client-credentials OAuth probe failed. Entra returned HTTP 401 `invalid_client`, `AADSTS7000215` (invalid client secret). The existing `ConnectionStrings__CrmConnection` secret must be updated with a valid client secret for the configured CRM application. No CRM read/write or synthetic contact creation was attempted.
- SharePoint Graph: app-only OAuth token acquisition **PASS**, but the token contains only the `Sites.Selected` application role. Reading the configured drive returns HTTP 403 `accessDenied`. The app needs an explicit site-level permission grant on the authoritative CRM SharePoint site, and the configured Drive ID must be confirmed against that site's document library. The authoritative CRM site could not be read while Dataverse authentication is failing. No folders or files were created and no shared secret was changed.
- Stripe: **BLOCKED** — only a live/restricted Stripe key is configured; no test-mode key/account is available. No Stripe API mutation or live payment was attempted.
- Apple and Google identity: **BLOCKED** — provider-issued test ID tokens and the matching configured audiences are required. Apple JWKS reachability alone does not validate a user's token.
- Firebase delivery: **BLOCKED** — requires a synthetic FCM registration token. OAuth access was verified, but no push was sent.
- SMS and call E2E: **BLOCKED** — requires an explicitly approved test recipient/caller and controlled test call. No customer-facing SMS or call was initiated.
- Audio recording: **BLOCKED** — the current bridge archives transcript text, but audio recording capture/archive is not implemented. Recording must remain disabled until caller-consent wording and retention/deletion policy are approved.

### Production safety

- Probe tasks were one-off Fargate tasks with no load balancer and no service association. All completed probe tasks exited with code 0 and stopped.
- The existing `serviceapp-net10-mobile-api-parallel` service remained on task-definition revision 10, desired/running count 1/1.
- No production API deployment, ECS service update, SQL write, CRM write, SharePoint write, Stripe transaction, push notification, SMS, or live call was performed.
- The dedicated ECR-publish role remains restricted to publishing images into the single `serviceapp-mobile-api` ECR repository; it has no ECS deployment or production write permissions.

### Final runtime status

The SQL authenticated connection, Firebase service-account OAuth, Twilio account authentication, Gemini API authentication, and Apple JWKS endpoint are now directly verified. The remaining non-PASS gates are blocked by the invalid CRM client secret, missing SharePoint site grant, absence of Stripe test credentials, missing provider-issued identity tokens, missing FCM test token, no approved SMS/call test recipient, and missing recording consent/retention requirements. These cannot be made PASS by changing application code alone or by using production credentials against real customers.
