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
