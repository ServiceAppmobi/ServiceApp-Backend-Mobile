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
