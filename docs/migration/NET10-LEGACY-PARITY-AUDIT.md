# .NET Framework 4.6.1 -> .NET 10 migration parity audit

Status: initial static source audit; no production code changed.
Date: 2026-12-20
Source repository: `ServiceAppmobi/ServiceApp-Backend` (branch `main`)
Target repository: `ServiceAppmobi/ServiceApp-Backend-Mobile` (branch `main`)
Working branch: `migration/legacy-parity-audit`

## Migration rule

The .NET 10 service must preserve the existing mobile-facing API contract and runtime behaviour. Do not remove legacy routes or change HTTP verbs, route templates, auth requirements, request binding, response shapes/status codes, serialization, validation, side effects, or integration behaviour as part of the migration. Keep the existing AI Receptionist work; reconcile its routes separately without breaking legacy mobile routes. No production deployment or infrastructure changes are authorized by this audit.

## Repositories and project targets confirmed

- Legacy application project: `RoyalApps/iZarzadca.csproj`, target framework `.NET Framework v4.6.1`.
- Legacy solution: `iZarzadca.sln`; additional projects include WebApi, Common, Data, Data.SqlServer, Web.Common, DataAccess, and WebApi.Tests.
- Target solution: `ServiceApp.Mobile.slnx`.
- Target API project: `src/ServiceApp.Mobile.Api/ServiceApp.Mobile.Api.csproj`, target framework `net10.0`.
- Target test project: `tests/ServiceApp.Mobile.Api.Tests/ServiceApp.Mobile.Api.Tests.csproj`.

## Confirmed high-priority parity gaps from controller comparison

These are source-level findings, not yet runtime-verified. They must be resolved or explicitly proven intentionally compatible before cutover.

### Routes/actions missing from the target controller surface

- Account: legacy `GetEmails`, `GetApartmentsList`, both `GetHomeScreenData` overloads, `PasswordReset`, `AppleLogin`, `GoogleLogin`, `FacebookLogin`, both credit-card actions, and related profile/account actions do not appear in the target AccountController method inventory.
- Client: legacy `TestPushing` action is absent.
- Community: legacy `GetCommunity`, `GetCommunityInfo`, `GetCommunityFinanceInfo`, `GetCommunityMembers`, and `GetCommunityManagement` are absent from the target CommunityController.
- Finance: legacy `GetIncomes`, `GetBills`, `GetInvoices`, and `GetProfits` are absent from the target FinanceController.
- Provider: legacy `AcceptanceCheckout`, `VerifyAcceptance`, `CancelAcceptance`, and `AcceptancePix` actions are absent from the target ProviderController.
- RealEstate: legacy `GetLocals`, `GetBasements`, `GetGarages`, and `GetParkings` are absent from the target controller; the target exposes a different `GetRealEstates` action.

### Contract differences requiring correction or proof

- Receptionist call status: legacy route uses HTTP PATCH `/api/tenants/{tenantId}/calls/{callId}`; target currently declares HTTP PUT. Preserve PATCH unless a verified client contract proves otherwise.
- Receptionist Twilio voice callback: legacy route `/api/receptionist/twilio/voice`; target exposes `/api/twilio/voice` and `/api/twilio/voice/{tenantId}`. Retain the legacy route as an alias while preserving the newer route.
- Receptionist Stripe webhook: legacy route `/api/billing/stripe-webhook`; target exposes `/api/billing/webhook`. Retain legacy route compatibility and verify signature/body handling.
- Payment authorization: legacy `create-payment-intent`, `use-payment-intent`, and `list-payment-methods` do not show the same explicit `ApiAuthorize` attribute in the legacy controller as the target. Verify global legacy filters and preserve the effective security behaviour exactly; do not silently strengthen/weaken auth.
- Checkout: legacy exposes anonymous `GetClientToken()` and authenticated `GetClientToken(customerId)`; target combines them into one optional-query action. Verify both legacy route/auth cases.
- Account: target controller method inventory omits several legacy account methods and social-login flows; do not assume these are unused.
- Authentication: target marks `IsTokenValid` as `AllowAnonymous`, unlike legacy controller; verify effective bearer/global filter behaviour and restore the old unauthenticated response contract.

### Infrastructure and middleware parity

- Legacy Web API configuration explicitly suppresses default host authentication, adds the OWIN OAuth bearer host filter and global `ApiKeyAuthorizeAttribute`, configures camelCase Newtonsoft JSON, disables reference preservation, and removes XML formatter.
- Target Program configures camelCase Newtonsoft JSON and a global API-key filter, plus JWT bearer auth. The complete effective behaviour of legacy `ApiKeyAuthorizeAttribute`, `ApiAuthorize`, OWIN token issuance/claims, localization/culture selection, and status/error mapping still requires a line-by-line comparison.
- Legacy application uses ASP.NET Identity/Owin and NHibernate/SQL/CRM dependencies. Target has a custom legacy identity service and modern CRM/SQL integrations; database schema, password hash compatibility, account-type claims, and transaction semantics need integration-level proof.
- Target appsettings contains `REPLACE_ON_SERVER` placeholders. Never deploy with placeholders; do not copy production secrets into source control.

## Existing compatibility test coverage observed

The target test file currently contains five tests: health, password-hash round-trip, successful token response using fakes, invalid token credentials using fakes, and token validity using a fake identity provider. These are useful smoke tests but do not compare the legacy service and target service, do not exercise real CRM/SQL/Stripe/Twilio/Firebase integrations, and do not cover the missing controller actions/routes above.

## Required next work

1. Build a complete endpoint manifest from legacy Web API attribute routes, convention routes, global filters, and action signatures. Include HTTP verb, full route, query/body/form binding, auth, headers, response status/schema, localization, and side effects.
2. Map each legacy endpoint to the target implementation. Mark each as exact, different, missing, or unverified.
3. Recover missing legacy actions using the original repository implementation and existing target abstractions; do not rewrite business rules from assumptions.
4. Add contract tests for route/verb/auth/body/status/JSON and parity tests for representative success/error/edge cases.
5. Compare serializer settings, JWT/OAuth token contract, culture headers, API-key filtering, error messages, date/decimal formatting, and CRM field mappings.
6. Run `dotnet test` and a .NET 10 Release build in CI. A passing build alone is not evidence of parity.
7. Only after owner approval and successful staging tests should production cutover be planned. Keep the .NET Framework service available for rollback.

## Explicit non-goals

- No production cutover.
- No changes to AWS/Elastic Beanstalk, RDS, DNS, S3, Resend, Twilio account configuration, or other infrastructure.
- No changes to iOS/Android clients to accommodate a changed backend contract.
- No removal or regression of AI Receptionist functionality.


## Second-pass security and integration findings (2026-12-20)

These findings were confirmed by reading the legacy and target Receptionist/Payment controller source. Matching route names alone do not establish parity.

### Critical: Receptionist tenant authorization is not preserved

- Legacy ReceptionistController contains explicit tenant-ownership checks: AuthorizeTenant, HasValidTenantKey, BearerMatchesTenantOwner, and ownership-proof logic. Tenant endpoints call these checks before reading or mutating tenant data.
- The target controller is class-level [AllowAnonymous]. Tenant endpoints including GetTenant, SaveConfig, RegisterPushToken, CreateLiveToken, ListCalls, UpdateCallStatus, ListBookings, forwarding, and billing access the tenant store without equivalent per-tenant authorization.
- This is a security regression. Do not expose the target service to production traffic until the legacy tenant access model (per-tenant x-api-key OR valid owner bearer identity, plus safe relinking rules) is restored and tested.
- Target ProvisionTenant also uses a simplified owner lookup/create flow and does not reproduce legacy authenticated-owner discovery, account linkage, safe relinking, Stripe ownership proof, and transient-Stripe retry handling. Supporting store/account interfaces must be ported and tested; copying helper methods alone is insufficient.

### Critical: Receptionist Stripe webhook is a no-op in target

- Legacy route: POST /api/billing/stripe-webhook. Legacy handler requires a configured webhook secret, reads the raw request body and Stripe signature header, verifies the event, and applies subscription/payment state changes to the Receptionist store.
- Target route: POST /api/billing/webhook. Target handler only returns { received = true }; it does not verify the Stripe signature or process events.
- Stripe may therefore consider events delivered while tenant subscription/payment state is never updated. Do not point the live Stripe webhook at this target handler. Restore signature verification and event processing before cutover, retaining the legacy URL as a compatibility alias.

### Critical: Twilio callback behaviour is incomplete

- Legacy voice callback route is /api/receptionist/twilio/voice (GET and POST). The legacy handler validates the Twilio request signature and performs call/tenant handling.
- Target voice callback routes are /api/twilio/voice and /api/twilio/voice/{tenantId}; the current implementation directly emits TwiML without legacy signature validation and call-processing behaviour.
- Legacy status callback is part of the call lifecycle; target /api/twilio/status simply returns { received = true }.
- Callback authenticity and call lifecycle/usage side effects are not preserved. Restore signature verification, tenant/call resolution, status/usage/minutes processing, and failure handling. Keep newer routes only as additive aliases.

### Critical: Payment webhook and provider acceptance operations are incomplete

- Legacy PaymentController webhook at POST /api/Payment/webhook reads the raw payload and Stripe signature, calls paymentRepository.HandleStripeWebhookEvent, and maps Stripe errors to HTTP responses.
- Target PaymentController.StripeWebhook only returns { received = true }; promotion notifications/payment state side effects are absent.
- Legacy Provider exposes card acceptance checkout, acceptance verification, cancellation, and PIX acceptance payment operations. Target ProviderController does not expose these methods; it only has the simpler AcceptOrder and MarkOrderAsPaid flow. Legacy actions include provider/order ownership checks, availability/race handling, Stripe payment verification/cancellation, PIX payer validation, and push notification after successful acceptance.
- Do not replace these operations with simplified methods. Port original repository operations and response contracts, including legacy route paths and status/error bodies.

### Additional Receptionist verb mismatch

- Legacy call status update is PATCH /api/tenants/{tenantId}/calls/{callId}; target currently exposes only PUT. Add PATCH compatibility without removing PUT, preserving legacy validation and response contract.

### Safe remediation order

1. Restore tenant authorization and secure provisioning/relinking before any public exposure.
2. Restore both Stripe webhook implementations (Receptionist subscription lifecycle and general Payment/promotion lifecycle), with raw-body signature verification and idempotent event processing.
3. Restore Twilio signature verification, voice/status processing, call/usage side effects, and the legacy callback route.
4. Restore Provider acceptance card/verify/cancel/PIX operations and push side effects.
5. Add route/auth/contract tests for all restored behaviour; run build and tests in CI.
6. Continue remaining controller parity work. Production and infrastructure remain untouched throughout this branch work.


## Remediation progress (branch `migration/legacy-parity-audit`)

### Implemented in branch

- Added `ReceptionistTenantAuthorizeAttribute` and applied it to all 18 tenant-scoped Receptionist routes. Access now requires either the tenant-specific `x-api-key` (constant-time comparison) or a validated bearer identity matching the stored owner through the target store's server-side account-linkage lookup. The shared app `Api-Key` and a request-body `UserId` are not accepted as proof for tenant access.
- Hardened `POST /api/tenants/provision`: a body-supplied owner ID can no longer disclose an existing tenant or its API key. Anonymous first-time provisioning requires the configured shared app key; recovery of an existing tenant requires its tenant key or an authenticated owner. Authenticated users create/recover under their token identity; an unrelated body tenant is left untouched.
- Changed tenant read responses to omit the private tenant API key; only the provision/recovery response returns it, consistent with the legacy controller's `BuildTenantInfo(..., includeApiKey)` contract.
- Added `PATCH` alongside `PUT` for `/api/tenants/{tenantId}/calls/{callId}` so the legacy HTTP verb remains supported.

### Verification

- Initial CI run for the unmodified parity branch completed successfully: restore, Release build, and tests all passed (run `50689786262`).
- CI after the tenant-authorization, route-verb, provisioning and API-key response changes completed successfully: restore, Release build and the existing test suite all passed on code commit `94f937f3dcc8b7c9e72ea89ba8c5b12334dc12f8` (run `50690318916`). The subsequent documentation-only commit does not change compiled code.

### Additional webhook safety guard


- The target Payment webhook no longer falsely acknowledges every request. It now requires a configured Stripe webhook signing secret, verifies the exact raw request body against `Stripe-Signature`, rejects missing/invalid signatures, and returns `503` for a verified `service_promotion` success event because recipient recomputation and push delivery are not yet ported. This deliberately prevents Stripe from treating an unfulfilled paid promotion as delivered. The legacy endpoint's actual promotion side effect is to recompute recipients and send `ServicePromotion` push notifications; the target currently has placeholder recipient lookup and no equivalent push adapter.
- Added a regression test asserting that the Payment webhook returns `503` when its signing secret is not configured. This is a fail-closed safety guard, not completion of webhook parity.

### Receptionist webhook safety guard

- The Receptionist Stripe webhook now verifies the raw body/signature, fails with `503` when the signing secret is missing, rejects invalid signatures, and exposes the legacy `POST /api/billing/stripe-webhook` path as an alias. For verified invoice, subscription, and tenant PaymentIntent events that require state mutation, it returns `503` until the legacy idempotent subscription lifecycle is ported; it no longer falsely acknowledges those events. A regression test covers the missing-secret case.

### Twilio voice compatibility progress

- Twilio incoming voice endpoint restores the legacy route alias `/api/receptionist/twilio/voice` (GET/POST), validates `X-Twilio-Signature` using HMAC-SHA1 over the public URL and sorted form parameters, resolves tenant by explicit tenant id or forwarded/destination phone, applies the paid-subscription + non-manual-mode gate, supports transfer/hangup fallback, and passes tenant/caller/call identifiers to the existing Gemini/Twilio WebSocket bridge. Signature comparison is constant-time. Missing/placeholder auth token now bypasses signature validation only in Development; other environments fail closed.
- Twilio status callback now supports `/api/twilio/status` and legacy alias `/api/receptionist/twilio/status`, verifies the same Twilio signature, requires tenant id + CallSid, normalizes Twilio terminal states to the mobile UI's existing `answered`/`missed` values, and updates the matching tenant call record through `ReceptionistStore.UpdateCallStatus`. Unknown states and missing identifiers are rejected; an unmatched call is acknowledged without falsely claiming it was updated.

### Still open

- Tenant provisioning does not yet port the complete legacy Stripe/account-based recovery and safe paid-tenant relinking algorithm; the new logic intentionally avoids disclosing or stealing an unproven tenant.
- Receptionist and Payment Stripe webhooks remain incomplete in target. Twilio status callback now has signature verification and call-state persistence, but the full Twilio lifecycle (including provider callback configuration, retries, and end-to-end usage reconciliation) still needs verification. No webhook URL should be switched to this backend.
- Continue with full legacy parity and dedicated authorization/webhook integration tests before any production exposure.


### Provider repository authorization regression found in the next pass

- Target `ProviderController.GetCompletedOrderDetails`, `GetAcceptedOrderDetails`, and `GetPendingOrderDetails` call `GetOrderDetails(orderId)`; the target repository retrieves the CRM order by GUID without verifying that the authenticated provider is linked to it.
- Target `ProviderOrderRepository.AcceptOrder` writes the authenticated CRM contact GUID into `new_firmaprzyjmujacazlecenie` as though it were an Account GUID, and does not verify the provider's active `new_z` dispatch record, inactive state, existing acceptance, or order availability.
- Target `RejectOrder` changes the order status without verifying an active dispatch record for the provider. `MarkOrderAsPaid` changes the paid flag using only the order GUID and no provider ownership check.
- This differs from legacy `ProviderRepository`: it resolves the provider's Account through `Account.PrimaryContactId`, validates the provider/order `new_z` relationship, checks inactive/already-accepted/closed/deleted states, and changes the correct CRM records. The legacy detail methods also filter by the provider's Account and acceptance/pending state.
- These target methods must not be used as evidence of parity and should not be exposed as safe until the CRM ownership and state checks are ported. Do not paper over this by adding controller-only checks; enforce the relationship in the repository immediately before CRM mutations.
- The target also currently reports an acceptance cost of `0m` and has no card/PIX acceptance checkout, verification, or cancellation contract. The legacy implementation resolves country-specific Stripe product/price, creates a PaymentIntent with order/provider metadata, verifies payment before final acceptance, and supports PIX. These operations remain open.

