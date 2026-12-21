# Production promotion readiness — .NET 10 WebService

Status: preparation only. This document does not deploy, merge, switch traffic, change DNS/ALB, modify the current WebService, or authorize production use.

## 1. Release principle

The production service remains authoritative until the owner explicitly approves a cutover. The .NET 10 service is promoted in immutable, reviewed stages:

1. source/contract gate;
2. build and security gate;
3. isolated integration gate;
4. isolated AWS ECS test deployment;
5. mobile-client compatibility gate;
6. production deployment approval;
7. controlled traffic cutover;
8. post-cutover verification and rollback window.

A successful .NET build or container health check is not proof of API parity and is never sufficient for production promotion.

## 2. Current release assessment

Current working branch: `migration/ecs-linux-readiness`
Current PR: #2 (draft; base `migration/legacy-parity-audit`)
Current branch head at document creation: `5bd6bb2cf14003ae55205a9f2aa84606203f891d`

| Gate | Current evidence | Production status |
|---|---|---|
| .NET 10 Release build / automated CI | Latest parity CI passed | CI-ready only |
| Linux amd64 image build and local /health smoke test | Latest ECS container validation passed | CI-ready only |
| Legacy API endpoint parity | Audit still lists missing/unverified actions and contract differences | BLOCKED |
| Tenant authorization and webhook security | Several protections ported; integration tests remain outstanding | NOT VERIFIED |
| Provider ownership and acceptance/payment rules | Ported areas require CRM/Stripe test verification; further parity remains | NOT VERIFIED |
| SQL + Dataverse integration | Read-only test probes exist; no successful isolated external run recorded | NOT VERIFIED |
| Stripe | Test-mode safety checks exist; full signed webhook/payment contract tests not complete | BLOCKED |
| Twilio | SMS sender abstraction added; call termination and full callback/usage lifecycle not fully isolated/tested | BLOCKED |
| Gemini | Local WebSocket fake/test seam not complete | BLOCKED |
| Push notifications / geofence | Some push and map routes ported; live-location storage and server-side proximity alerts remain open | BLOCKED for those flows |
| iOS + Android compatibility | Automated contract parity and both-client staging run not complete | BLOCKED |
| Isolated AWS ECS test environment | No verified isolated ECS deployment recorded | NOT STARTED |
| Production infrastructure/cutover | No production deployment artifact or approved cutover prepared | NOT AUTHORIZED |

## 3. Mandatory blockers before any production deployment

These must be closed with code and evidence, not merely checked off by assertion:

- Complete the endpoint manifest comparing every legacy route, HTTP verb, route template, auth/filter, request binding, response schema/status, localization and side effects with .NET 10.
- Restore or explicitly disposition every missing legacy Account, Community, Finance, Provider, RealEstate and Client action listed in `NET10-LEGACY-PARITY-AUDIT.md`.
- Prove token issuance/validation, API-key filtering, password hash compatibility, account claims, error mapping, JSON/date/decimal formatting and culture behavior against the legacy service.
- Complete provider/order ownership enforcement at repository mutation boundaries and verify race/concurrency behavior against an isolated CRM sandbox.
- Complete Receptionist tenant provisioning/recovery parity and verify that no tenant can be disclosed, stolen or relinked without legacy-equivalent proof.
- Complete signed Stripe test-mode tests for both payment webhooks, idempotency, subscription lifecycle, provider acceptance, promotion card/PIX, failure, cancellation and retries.
- Complete Twilio signature/callback/status/call-usage tests and mock all outbound transports by default.
- Complete Gemini WebSocket fake-peer tests for setup, audio/transcript/tool frames, disconnects, cancellation and cleanup.
- Decide and implement safe persistence and event contracts for provider live location and 2 km / 200 m proximity notifications before claiming those functions migrated.
- Run end-to-end API contract suites against both existing iOS and Android test builds using synthetic test identities and data.
- Run the full suite in an isolated AWS ECS Linux environment with a dedicated test database, CRM sandbox/stub and provider test transports.
- Resolve all high/critical security findings, including the forwarded-header trust boundary. Do not clear trusted proxy/network lists indiscriminately in production; configure only the actual ALB/VPC proxy trust boundary after infrastructure inspection.

## 4. Production promotion package to prepare

Before requesting production approval, attach these immutable artifacts to a release record:

- exact source commit SHA and reviewed PR;
- successful Release build and complete test reports;
- linux/amd64 image digest (not a mutable tag);
- SBOM and dependency/security scan output;
- endpoint parity matrix with zero unexplained missing/different entries;
- SQL/CRM/Stripe/Twilio/Gemini test reports with test environment identifiers (never secrets);
- iOS and Android staging test results;
- database compatibility/migration report, including proof no destructive schema operation is required;
- production configuration manifest listing required secret names and non-secret settings, with no secret values;
- IAM/network/security-group review and health/readiness check definitions;
- deployment plan, owner-approved change window, monitoring dashboard links and rollback operator.

No secret, access token, connection string, production customer data or private key may be placed in GitHub, build artifacts, issue comments or this release record.

## 5. Safe deployment sequence once all gates pass

1. Build once from the approved immutable commit; publish the image to the designated production ECR repository only after approval. Record and deploy by digest.
2. Create/update only the explicitly approved .NET 10 ECS service/task definition. Keep the existing production WebService, database, mobile apps, Stripe configuration and current traffic path unchanged at this stage.
3. Inject production secrets from the approved secret store at runtime using a least-privilege task role. Never bake secrets into the image.
4. Run deployment circuit breaker/automatic rollback and health checks. Confirm private task networking, ALB target health and application logs.
5. Keep the new service dark (no customer traffic) while running production-safe read-only smoke tests. Do not send real SMS/calls or create real payments as smoke tests.
6. If a parallel/canary path is explicitly approved, route only a controlled, reversible fraction of traffic after compatibility and data-write ownership are documented. Do not allow old and new services to perform conflicting writes.
7. Increase traffic only after monitoring latency, 4xx/5xx, auth failures, SQL/CRM errors, payment/webhook outcomes and mobile API behavior.
8. Switch all traffic only after explicit owner approval and a documented successful canary window.

Important: the production topology, account, VPC, ALB, ECR repository, secret paths, database ownership and current WebService hosting must be verified before this sequence is converted into executable infrastructure changes. Do not infer or hardcode them from test configuration.

## 6. Database and data safety

- Do not create a second production database or replace the existing production database.
- Do not run schema changes until the legacy schema and actual production database state have been compared and a reversible migration plan is approved.
- Prefer backward-compatible additive schema changes. Every schema change needs backup/restore proof and a tested rollback or forward-fix plan.
- Never run test fixtures, cleanup scripts, synthetic identities or destructive migration tests against production.
- Verify old and new service compatibility with the same existing schema before any cutover.
- Document which service owns writes during canary; avoid dual writes unless an explicit idempotent design exists.

## 7. Rollback plan

Rollback must be executable without rebuilding:

- Keep the current production WebService deployment and its known-good configuration available.
- Keep the previous ALB listener/routing configuration or an equivalent reversible traffic switch.
- If the new service fails health, auth, parity, payment/webhook, CRM or mobile checks: stop increasing traffic, route traffic back to the existing WebService, and disable the new target.
- Do not roll back by deleting or restoring the production database. If a schema change has occurred, use the pre-approved compatible rollback/forward-fix procedure.
- Preserve logs, request/correlation IDs and deployment metadata for diagnosis.
- Verify existing iOS and Android apps work against the original service after rollback.
- Record the incident, exact trigger, affected release SHA/image digest and recovery evidence.

## 8. Go / no-go decision

GO requires every mandatory blocker in section 3 to be closed, all evidence in section 4 attached, isolated staging green, and explicit owner approval for the specific production change.

NO-GO if any parity item is missing/unverified, an external integration is only mocked but is required for the release, a production secret or endpoint is ambiguous, network isolation/trust is unproven, the rollback path is untested, or either mobile client has not passed staging compatibility.

## 9. Current operational boundary

This branch may continue implementing and testing migration code and preparing release evidence. It must not merge to the production branch, publish a production image, create or alter production AWS resources, change ALB/DNS/webhooks, modify production secrets/database, or move customer traffic without a separate explicit production authorization.
