# Isolated integration test plan

This is the execution contract for SQL, Dataverse, Stripe, Twilio and Gemini integration tests.
It is separate from production configuration. Never copy production secrets, database connection
strings, tenant data, phone numbers, webhook secrets, payment identifiers or customer records here.

## Safety invariants

- Run only against an isolated test account, test database and synthetic tenant records.
- Never point test workloads at production SQL/RDS, production CRM, Stripe live mode, production Twilio
  account/number, or production Gemini key.
- Test jobs have no production credentials and must not inherit production environment variables.
- No real SMS, WhatsApp, phone call, payment, refund, subscription or customer record is permitted.
- Missing or ambiguous isolation markers are a hard stop, not a successful skipped test.
- Use dedicated test-only secrets and least-privilege credentials. Rotate them after testing.
- This suite provisions no AWS resources. Provisioning is separate and requires verified account,
  region, VPC and route isolation.

## A. SQL Server — read-only probe

Required variables:
- SERVICEAPP_TEST_SQL_CONNECTION_STRING
- SERVICEAPP_TEST_SQL_DATABASE

Database name must contain "test", server must be explicit, encryption enabled, connection timeout at
most 15 seconds, and pooling disabled. The permitted statement is SELECT 1 only. A later schema
migration test must use an ephemeral isolated database with synthetic fixtures.

Pass: encrypted connection succeeds and scalar result is 1.
Fail: wrong database marker, connection/TLS failure or access to a non-test host.

## B. Dynamics / Dataverse sandbox — read-only probe

Required variables:
- SERVICEAPP_TEST_CRM_CONNECTION_STRING
- SERVICEAPP_TEST_CRM_ENVIRONMENT=sandbox

Authenticate through the application's CrmClientFactory and execute only WhoAmI. No create, update or
delete requests are allowed.

Pass: sandbox marker matches and WhoAmI returns a non-empty user ID.
Fail: missing marker, production marker, authentication failure or empty identity.

## C. Stripe test mode

Required variables:
- SERVICEAPP_TEST_STRIPE_SECRET_KEY (must begin with sk_test_)
- SERVICEAPP_TEST_STRIPE_PUBLISHABLE_KEY (must begin with pk_test_)
- SERVICEAPP_TEST_STRIPE_WEBHOOK_SECRET (dedicated test endpoint secret)

Use a fake HTTP transport for deterministic contract tests and Stripe test mode only for optional
provider sandbox tests. Verify customer tenant metadata, PaymentIntent amount/currency/metadata,
webhook signature validation, duplicate-event idempotency, successful PIX/card activation, failed
payment non-activation, cancellation and paid-through entitlement expiry.

Hard fail before constructing a Stripe client if either key is live-mode. Never issue real charges.

## D. Twilio

Default test transport is an in-memory fake. It records intended outbound SMS/call operations and
returns synthetic provider responses; it must not resolve public Twilio endpoints or send traffic.

Required marker:
- SERVICEAPP_TEST_TWILIO_TRANSPORT=mock

Test callback notification, booking confirmation, invalid E.164 destinations, missing tenant entitlement,
SMS failure handling and duplicate callback notification. Verify call history still records a callback
when the fake transport reports a send failure.

Optional Twilio sandbox tests require a separately approved test account and verified test destination.
Do not place its credentials in general CI variables.

## E. Gemini Live

Default test transport is a local in-memory WebSocket peer; no Gemini endpoint or API key is used.

Required marker:
- SERVICEAPP_TEST_GEMINI_TRANSPORT=mock

Feed synthetic Twilio start/media/stop events and canned Gemini setupComplete, transcription, audio and
function-call frames. Verify greeting trigger, audio payload conversion, transcript capture, tool response
format, cancellation and clean shutdown. Test malformed frames and disconnects. No real caller audio
or personal data is permitted.

Optional provider sandbox smoke tests require a dedicated test API key and explicit approval. Keep them
separate from normal CI.

## Execution order

1. SQL read-only probe and isolated schema migration test.
2. Dataverse sandbox WhoAmI and synthetic-record read tests.
3. Stripe fake-transport contract tests, then optional Stripe test-mode webhook/payment tests.
4. Twilio fake-transport tests.
5. Gemini local WebSocket peer tests.
6. Combined API test run with all external transports mocked.
7. Only after all stages pass: deploy to a verified isolated AWS test environment and test with mobile
   test builds. Physical devices remain the final user-run stage.

## Current implementation status

- SQL read-only probe: present in SqlAndCrmIntegrationTests.cs; requires test connection settings.
- Dataverse WhoAmI probe: present in SqlAndCrmIntegrationTests.cs; requires sandbox connection settings.
- Stripe, Twilio and Gemini provider-level integration fixtures: not yet implemented. Existing application
  code constructs provider SDK clients and WebSockets directly in places; deterministic tests need
  injected transport/client abstractions rather than test credentials placed into CI.
- This document does not claim that any external provider has been contacted or validated.
