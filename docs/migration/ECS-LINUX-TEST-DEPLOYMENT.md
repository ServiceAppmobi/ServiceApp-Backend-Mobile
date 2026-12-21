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
- Supply existing SQL and CRM connection strings plus the existing Stripe, Twilio,
  Gemini/Google and Firebase settings through the test task configuration.
- Configure CloudWatch Logs and retain enough history to diagnose startup and integration
  failures.
- Use the existing database only after confirming the test environment is isolated and
  schema-compatible. Do not point test tasks at production data or run schema changes
  against production.

## Required test sequence

1. Build the image in CI for linux/amd64. This workflow builds but never pushes an image.
2. In an isolated AWS test account/VPC, push the reviewed image to a test ECR repository
   and run a one-task ECS Fargate service behind a test ALB.
3. Confirm the task is non-root, remains stable, and the ALB receives HTTP 200 from
   `/health`.
4. Verify SQL connectivity and existing-schema compatibility without destructive changes.
5. Exercise the mobile API contract using test credentials and sanitized fixtures.
6. Verify Dynamics CRM, Stripe test mode/webhooks, Twilio test number/SMS/voice, and
   Gemini test credentials independently. Record request IDs and outcomes; do not use
   real customer charges or production messaging.
7. Run end-to-end mobile API tests from both existing mobile clients/test builds.
8. Only after all results are green, schedule physical iPhone and Android testing.

## Explicit non-goals

- No production ECS service, production ECR push, DNS change, ALB cutover, or production
  database migration is performed by this branch.
- No new database or replacement of the existing database.
- No change to mobile API routes, payloads, authentication, or business behavior is intended.
