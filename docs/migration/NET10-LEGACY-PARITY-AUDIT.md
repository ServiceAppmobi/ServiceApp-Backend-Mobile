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


- The target Payment webhook requires a configured Stripe signing secret, verifies the exact raw request body against `Stripe-Signature`, and rejects missing/invalid signatures. The legacy `service_promotion` fulfillment path is now ported: on a verified `payment_intent.succeeded`, it recomputes nearby CRM contacts and sends the `ServicePromotion` FCM action with the legacy deep-link payload. The webhook returns `503` if recipient resolution or dispatch throws, rather than acknowledging an unfulfilled paid campaign.
- A regression test still asserts `503` when the Payment webhook signing secret is not configured.

### Receptionist webhook safety guard

- The Receptionist Stripe webhook now verifies the raw body/signature, fails with `503` when the signing secret is missing, rejects invalid signatures, and exposes the legacy `POST /api/billing/stripe-webhook` path as an alias. For verified invoice, subscription, and tenant PaymentIntent events that require state mutation, it returns `503` until the legacy idempotent subscription lifecycle is ported; it no longer falsely acknowledges those events. A regression test covers the missing-secret case.

### Twilio voice compatibility progress

- Twilio incoming voice endpoint restores the legacy route alias `/api/receptionist/twilio/voice` (GET/POST), validates `X-Twilio-Signature` using HMAC-SHA1 over the public URL and sorted form parameters, resolves tenant by explicit tenant id or forwarded/destination phone, applies the paid-subscription + non-manual-mode gate, supports transfer/hangup fallback, and passes tenant/caller/call identifiers to the existing Gemini/Twilio WebSocket bridge. Signature comparison is constant-time. Missing/placeholder auth token now bypasses signature validation only in Development; other environments fail closed.
- Twilio status callback now supports `/api/twilio/status` and legacy alias `/api/receptionist/twilio/status`, verifies the same Twilio signature, requires tenant id + CallSid, normalizes Twilio terminal states to the mobile UI's existing `answered`/`missed` values, and updates the matching tenant call record through `ReceptionistStore.UpdateCallStatus`. Unknown states and missing identifiers are rejected; an unmatched call is acknowledged without falsely claiming it was updated.

### Still open

- Tenant provisioning does not yet port the complete legacy Stripe/account-based recovery and safe paid-tenant relinking algorithm; the new logic intentionally avoids disclosing or stealing an unproven tenant.
- Receptionist Stripe subscription/invoice lifecycle event handling has now been ported in the latest follow-up (invoice paid/failed, subscription updated/deleted, and legacy one-off PaymentIntent succeeded/failed). It still requires signed Stripe test-mode integration testing. Payment `service_promotion` webhook fulfillment and the current iOS Brazil promotion PIX callback (`POST /api/PixPayment/PromotionPix`) are also present but the PIX path still requires Stripe test-mode end-to-end verification. No webhook URL should be switched to this backend until these paths are closed and tested.
- Twilio status callback now has signature verification and call-state persistence, but the full Twilio lifecycle (including provider callback configuration, retries, and end-to-end usage reconciliation) still needs verification.
- Continue with full legacy parity and dedicated authorization/webhook integration tests before any production exposure.


### Provider repository authorization regression found in the next pass

- Target `ProviderController.GetCompletedOrderDetails`, `GetAcceptedOrderDetails`, and `GetPendingOrderDetails` call `GetOrderDetails(orderId)`; the target repository retrieves the CRM order by GUID without verifying that the authenticated provider is linked to it.
- Target `ProviderOrderRepository.AcceptOrder` writes the authenticated CRM contact GUID into `new_firmaprzyjmujacazlecenie` as though it were an Account GUID, and does not verify the provider's active `new_z` dispatch record, inactive state, existing acceptance, or order availability.
- Target `RejectOrder` changes the order status without verifying an active dispatch record for the provider. `MarkOrderAsPaid` changes the paid flag using only the order GUID and no provider ownership check.
- This differs from legacy `ProviderRepository`: it resolves the provider's Account through `Account.PrimaryContactId`, validates the provider/order `new_z` relationship, checks inactive/already-accepted/closed/deleted states, and changes the correct CRM records. The legacy detail methods also filter by the provider's Account and acceptance/pending state.
- These target methods must not be used as evidence of parity and should not be exposed as safe until the CRM ownership and state checks are ported. Do not paper over this by adding controller-only checks; enforce the relationship in the repository immediately before CRM mutations.
- The target also currently reports an acceptance cost of `0m` and has no card/PIX acceptance checkout, verification, or cancellation contract. The legacy implementation resolves country-specific Stripe product/price, creates a PaymentIntent with order/provider metadata, verifies payment before final acceptance, and supports PIX. These operations remain open.




### Notification and geofence migration update (2026-12-21)

- Added a Firebase Admin push adapter to the .NET 10 API. It preserves the legacy FCM data keys (alert and the existing PushActionType key) and notification title/body. It also adds iOS routing fields (type and orderId) without removing Android-compatible keys: ProviderServicePending -> NewEnquiry, ClientServiceAccepted -> OrderAccepted, ProviderServiceClosed -> OrderCompleted, ProviderServiceRating -> OrderRated, and ServicePromotion -> ServicePromotion.
- Ported CRM device lookup for new service dispatches and active device registrations. Corrected the CRM inactive device status to legacy value 100000000 (not 2).
- Connected push triggers for new service requests, successful provider acceptance, client order closure, client rating, and paid service promotion. Restored the legacy new-service response fields (Id, sendPushResult, deviceRegistrations) and provider acceptance response fields (sendPushResult, deviceRegistrations). Payment completion remains distinct from acceptance; it does not send a duplicate acceptance push.
- Added provider service-area GET/PUT routes backed by the existing CRM account option set new_obszardzialalnosci, and corrected parsing of contact GPS coordinates stored as CRM strings.
- Added GET /api/Provider/Arrival/Orders for active, confirmed provider orders and GET /api/Service/GetOpenRequestsMap for nearby provider pins. The POST /api/Provider/Arrival/{orderId}/Location route validates ownership and coordinates but deliberately returns 503 arrival_location_storage_not_configured: no safe provider-live-location CRM entity/field exists in the migrated schema. It does not overwrite the customer's fixed service-address coordinates.
- Added the current iOS promotion-policy, audience, quote, Stripe checkout, campaign verification and cancellation routes. Pricing is resolved from the active Stripe Service Promotion product/price whose unit label matches the provider's CRM country. Checkout uses the client idempotency key and preserves the promotion metadata consumed by the FCM webhook.
- The Brazil promotion PIX endpoint (/api/PixPayment/PromotionPix) was added in the subsequent Payment / acceptance follow-up section below and is awaiting Stripe test-mode verification. Still not ported: durable provider live-location storage and server-side 2 km/200 m arrival notification dispatch, and backend triggers for OrderExpired, SavedSearchAvailable, PromotionReminder, and geofence_demand. The iOS app creates some local notifications itself (calendar reminders, arrival wakeup, partner proximity); those are not server push triggers. These missing flows are not represented as complete.

### Verification after notification/geofence work

- Release build and the existing automated test suite passed for the notification/geofence code commit f36dcfef7609f56098371ecfd103d7938074abf8 (run 50696093790).
- Release build and tests also passed for promotion policy/audience/quote/checkout/campaign routes commit 2aba148264478fca384ee04c146f4dce222b27e4 (run 50696278395).
- The subsequent GPS-string parsing correction and latest repository changes are being checked by CI; verify the newest branch run before calling this workstream green.


### Payment / acceptance follow-up (2026-12-21)

- Added a CRM-backed provider acceptance eligibility read to the .NET 10 repository. It resolves the provider Account through the Contact's primarycontactid, checks the matching new_z dispatch record, detects an existing acceptance, inactive dispatch, closed/deleted/rejected order states, and reproduces the legacy two-part acceptance-fee switch (provider Contact flag + Country new_servicefee). This is eligibility data only; it does not accept or mutate the order.
- Added POST /api/PixPayment/PromotionPix for the iOS promotion flow. It validates payer fields and CPF/CNPJ digit length, verifies that the referenced promotion PaymentIntent belongs to the authenticated provider and Stripe customer, enforces BRL, creates a separate PIX PaymentIntent bound to the original campaign, and returns the PIX copy/paste code, QR image URL, expiry, amount and currency.
- Promotion verification now checks the original card PaymentIntent and then looks for a succeeded PIX PaymentIntent bound to that same campaign. Campaign verification and cancellation enforce provider ownership. Cancelling a campaign also cancels its pending PIX PaymentIntent; a campaign with a succeeded card or PIX payment cannot be cancelled.
- The legacy repository has no PromotionPix implementation to port; the new route was implemented against the current iOS request/response contract and the existing promotion PaymentIntent metadata. It still requires Stripe test-mode integration testing with a real BRL campaign and a verified webhook before any production use.
- Ported the provider acceptance payment cycle to the .NET 10 API: POST /api/Provider/AcceptanceCheckout, POST /api/Provider/VerifyAcceptance, POST /api/Provider/CancelAcceptance and POST /api/PixPayment/AcceptancePix. The checkout response now includes the legacy PaymentSheet contract (PaymentIntent client secret, publishable key, Stripe customer and ephemeral key); PIX returns the original acceptance/campaign identifiers, copy-paste code, QR URL, expiry and amount fields.
- Restored legacy Stripe acceptance product resolution for Brazil, Mexico, Spain, Canada, USA and configured LATAM countries, including generic description/unit-label fallback and decimal unit amount handling. Stripe customer IDs are reused and persisted in the existing AspNetUserDetails record.
- Acceptance is applied to CRM only after payment verification (or when the fee is not required). CRM updates run in a transaction and use row-version concurrency checks so two providers cannot both claim the same order. The transaction closes competing active dispatch records. Legacy request payloads using id as well as orderId are accepted.
- Payment verification and cancellation preserve legacy ownership binding, including older PaymentIntents without provider_id metadata when the Stripe customer binds the provider. Cancellation validates the requested PaymentIntent and best-effort cancels other still-payable intents for that order/provider.
- These endpoints have passed .NET 10 build/test CI on the verified commits listed below. Live Stripe test-mode payments, CRM concurrency against the connected Dataverse environment, and iOS/Android PaymentSheet/PIX device tests remain outstanding; do not treat these as production-verified.
- Still open: no provider-live-location field/entity or agreed mobile notification contract for server-side arrival proximity was found in the legacy CRM schema. The upload endpoint remains fail-closed; do not write into the customer's fixed service-address coordinates. Implementing durable provider GPS and 2 km / 200 m alerts requires an additive storage/schema decision and confirmation of the iOS/Android event payloads.
- Receptionist call usage now bills minutes only when a Twilio CallSid is first inserted, within the same SQL transaction as the call record; duplicate bridge completion/retry no longer double-bills. Call records are persisted in a finally path when the Gemini bridge exits unexpectedly, and a Twilio completed callback no longer overwrites an AI-created callback outcome. End-to-end Twilio/Gemini and usage-limit tests with the configured provider remain outstanding.


### Receptionist billing webhook follow-up (2026-12-21)

- Ported the legacy signed Stripe event handling for invoice.paid, invoice.payment_failed, customer.subscription.updated, customer.subscription.deleted, payment_intent.succeeded and payment_intent.payment_failed.
- Invoice and subscription events resolve the tenant by signed metadata, subscription id or Stripe customer id, resolve the configured plan from the Stripe price id, enforce currency matching, update subscription/paid-through state and preserve the legacy paid-period access window after a failed renewal.
- Usage minutes reset only when a new paid period opens; duplicate invoice/subscription events for the same period do not reset minutes again. Legacy one-off Receptionist PaymentIntents are checked against tenant, plan, amount and currency metadata before activation. Failed one-off payments gate AI mode as in the legacy implementation.
- Persistence/processing exceptions return HTTP 503 so Stripe retries instead of receiving a false acknowledgement. Signed integration tests with Stripe test-mode fixtures remain required; this code has not been exercised against a live Stripe account.


### Follow-up verification (2026-12-21)

- Provider acceptance Stripe contract, country-specific product resolution, legacy request aliases, CRM transaction concurrency checks, persisted Stripe customer resolution across PaymentController flows, and receptionist call usage idempotency were added on branch migration/legacy-parity-audit. Release build and automated tests passed for code commit c04aaab660cd644213947dea6f3b1ace0d6e2d97 (GitHub Actions run 50761163429).
- No production deployment, database mutation, or mobile device test was performed during this work.
