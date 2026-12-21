# ECS Linux test deployment readiness

This document describes the non-production ECS target for the .NET 10 WebService.
It does not authorize or perform a production deployment.

## Container contract

- Image: multi-stage .NET 10 Linux image from the repository Dockerfile.
- Process: `dotnet ServiceApp.Mobile.Api.dll`.
- Listener: TCP 5000.
- Run as the non-root `APP_UID` user supplied by the official .NET 10 runtime image.
- ALB target-group health check: `GET /health`, success code `200`.
- The health endpoint is intentionally a liveness check only. It does not depend on SQL,
  Dynamics CRM, Stripe, Twilio, or Gemini; an external dependency outage must not create
  an ECS restart loop.

## ECS service settings to validate in the test account

- Launch type: ECS on Fargate, Linux, x86_64.
- Task CPU/memory: select from measured load; do not guess production sizing.
- Container port: 5000/TCP.
- ALB target group: HTTP health path `/health`, healthy matcher `200`.
- Deployment circuit breaker with rollback enabled for the test service.
- Keep task private; expose ingress only through the intended ALB/security-group path.
- Store secrets in AWS Secrets Manager or SSM Parameter Store and inject them as task
  secrets. Never bake credentials into the image or commit them to appsettings files.
- Use a dedicated test database instance containing synthetic fixtures only. Do not reuse
  production SQL connection strings, production credentials, production snapshots, or
  customer data. No schema migration may target the production database.
- Use a Dynamics CRM sandbox/test tenant or a stub with synthetic contacts. Do not connect
  the test task to the production CRM tenant or write to real contacts.
- Use Stripe test-mode keys and test webhook secrets only. Add a startup guard that rejects
  live-mode Stripe credentials whenever `ASPNETCORE_ENVIRONMENT=Test`.
- Use Twilio test credentials/test numbers or a mock transport. Disable real outbound SMS,
  WhatsApp and voice calls by default; enable a limited test only against an explicitly
  designated test destination. Use Gemini/Google/Firebase test credentials or mocks.
- Never copy production secrets into the test task. Store only test-specific secrets in
  a dedicated test Secrets Manager path or SSM parameter namespace.
- Configure CloudWatch Logs and retain enough history to diagnose startup and integration
  failures.
- Use the existing database only after confirming the test environment is isolated and
  schema-compatible. Do not point test tasks at production data or run schema changes
  against production.

## Required test sequence

1. Build the image in CI for linux/amd64. This workflow builds but never pushes an image.
2. First verify the AWS account ID, region, VPC/subnets/routes, security groups and
   outbound paths. Use a dedicated isolated test VPC with no peering, VPN, Transit Gateway,
   shared routes or security-group access to production. If that isolation cannot be proven,
   stop without creating resources. Then push the reviewed image to a test-only ECR tag and
   run a one-task ECS Fargate service; do not create a public endpoint unless separately
   required and explicitly restricted to an allowlisted test IP.
3. Confirm the task is non-root, remains stable, and the test-only health endpoint returns HTTP 200 from
   `/health`.
4. Verify connectivity only to the dedicated test database; run schema compatibility tests
   against synthetic fixtures and a disposable database copy with no production data.
5. Exercise the mobile API contract using test credentials and synthetic fixtures.
6. Verify the CRM sandbox/stub, Stripe test mode/webhooks, Twilio test transport and Gemini
   test credentials independently. Record request IDs and outcomes. No live charges,
   production contact writes, or real customer messaging are permitted.
7. Run end-to-end mobile API tests from both existing mobile clients/test builds.
8. Only after all results are green, schedule physical iPhone and Android testing.

## Hard isolation gates

- If the AWS account identity, region, network isolation, or destination endpoint cannot be
  verified, do not create or start any AWS resource.
- If a test-only database, CRM tenant, payment key, webhook secret, or messaging destination
  is unavailable, mock that integration and record it as not yet externally validated.
- Tag every temporary AWS resource with `Environment=test`, `Project=ServiceApp`, and an
  expiry date. Keep the service stopped or at desired count zero when tests are not running.
- Use a separate test log group and narrowly scoped task/execution roles. No production IAM
  roles, task definitions, secrets, database security groups, ALB or DNS records may be changed.

## Explicit non-goals

- No production ECS service, production ECR push, DNS change, ALB cutover, or production
  database migration is performed by this branch.
- No new database or replacement of the existing database.
- No change to mobile API routes, payloads, authentication, or business behavior is intended.
