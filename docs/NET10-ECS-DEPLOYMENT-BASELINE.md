# ServiceApp .NET 10 ECS deployment baseline

Verified: 2026-12-25 (read-only AWS and GitHub inspection)

## Mandatory deployment target

All backend deployments for the mobile API must target the existing .NET 10 service on AWS ECS/Fargate in `eu-west-2`. Do not deploy this API through Elastic Beanstalk, do not create a second ECS service, and do not switch traffic to another backend without explicit approval.

## Current live routing and runtime

- ECS cluster: `default`
- ECS service: `serviceapp-net10-mobile-api-parallel`
- ECS service state: `ACTIVE`, desired/running tasks: `1/1`
- Task definition: `serviceapp-net10-mobile-api:31`
- Running image: `serviceapp-mobile-api:afdd87ce980cd007c2cf7d5415cf200ae77e0a9e`
- Image source commit is present on repository `main`.
- Region/compute: `eu-west-2`, Fargate, Linux x86_64, container port `5000`
- Target group: `serviceapp-net10-api-ip`; registered target reported healthy.
- HTTPS ALB host-header rule: `api.serviceapp.mobi` forwards to `serviceapp-net10-api-ip`.
- Both mobile repositories currently configure `https://api.serviceapp.mobi` as the production API host.
- Target-group health check is intentionally `GET /Token` with expected HTTP status `405`; do not change it to a generic 200 check without verifying the application contract.

## Configuration observations

- The ECS task definition injects the existing SQL, CRM, Gemini, Twilio, Firebase, APNs and Stripe secret references.
- The existing Secrets Manager configuration also contains SharePoint tenant/client/drive keys, but task-definition revision 31 does **not** map those SharePoint keys into the container.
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
