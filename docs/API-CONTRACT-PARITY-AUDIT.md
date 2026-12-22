# Mobile API contract parity audit

Audit date: 2026-12-22  
Target branch: `fix/mobile-order-state-parity`  
Legacy source: `ServiceAppmobi/ServiceApp-Backend`  
Android consumer: `ServiceAppmobi/2026.10.10-Android-ServiceApp`

## Confirmed matching contracts

- `POST /api/Payment/create-setup-intent` exists in the .NET 10 API. Its response includes both `clientSecret` and `setupIntentClientSecret`, plus `customerId`, ephemeral-key aliases and `publishableKey`. These fields cover the current Android `StripeSetupIntentModel` contract.
- `DELETE /api/Account/CreditCard` exists and detaches a saved Stripe payment method.
- The current Android `ProfileApi` calls the SetupIntent route and DELETE route; it does not call the legacy raw-card POST.
- The legacy `POST /api/Account/CreditCard` raw PAN endpoint is intentionally rejected with 501 in the new API. This is the correct security boundary; Android must continue using Stripe's SDK/SetupIntent flow.
- `GET /api/Account/contact/serviceEnabled`, `GET /api/Payment/list-payment-methods`, `GET /api/Payment/info-credit-card`, acceptance checkout/verify/cancel, PIX acceptance, and the core provider/client order actions have corresponding new API actions.

## Previously missing Android-consumed contracts — implemented on the PR branch

The correct legacy source was found in `ServiceAppmobi/ServiceApp-Backend` (`RoyalApps/Areas/api/Controllers/AccountController.cs` and `RoyalApps/Areas/api/Repositories/AccountRepository/AccountRepository.cs`). The older `2026.10.10-WebService` repository is only a placeholder and was not the source of truth.

| Legacy contract | Current Android caller | .NET 10 API status |
|---|---|---|
| `GET /api/Account/GetApartmentsList` | `HomeApi.getApartmentList()` | Implemented using the legacy CRM apartment relationships and Tenant/Owner role mapping |
| `GET /api/Account/GetHomeScreenData?apartmentId=...` | `HomeApi.getHomeScreenData(apartmentId)` | Implemented with CRM balance, rent, due-date and payment history; verifies apartment ownership before returning data |
| `POST /api/Account/GoogleLogin` | `SocialApiService.signInWithGoogle()` | Implemented with Google tokeninfo issuer, audience, expiry and verified-email checks; issues a ServiceApp JWT only after resolving an existing account |
| `POST /api/Account/FacebookLogin` | `SocialApiService.signInWithFacebook()` | Implemented with Facebook debug_token app binding, expiry and /me verification; issues a ServiceApp JWT only after resolving an existing account |

Compatibility tests were added for route presence, authentication on the apartment endpoints, rejection of missing social tokens, and the legacy JSON response fields. The Google audience defaults to the legacy public mobile client ID; Facebook uses the legacy public mobile app ID. The Facebook app secret must be supplied only through server-side configuration (`Facebook:AppSecret` or `FacebookSecret`) and must never be embedded in Android or source control. CI for the final commit is pending; the contracts are not marked validated until that run passes.

## Registration response parity

- `GET /api/Account/GetUserDataByPhone?phoneNumber=...&smsCode=...` now returns the profile with `accessToken` and `userName`, as required by Android `PhoneActivateView`.

## Stripe SetupIntent verification boundary

- Route registration and authentication are now covered by `CreateSetupIntent_RouteExistsAndRequiresAuthentication`.
- This test does not perform a live Stripe API call and does not prove that the configured Stripe secret, publishable key, ephemeral-key API version, or PaymentSheet confirmation works end-to-end.
- Do not use a live Stripe key for automated SetupIntent creation. Add an isolated Stripe sandbox/test key and run an end-to-end test before marking this blocker fully closed.

## Completion rule

Do not mark the legacy API migration complete until the four Android-consumed missing endpoints above are implemented and covered by compatibility tests, and the registration response discrepancy has been resolved. Physical-device validation remains a separate final step.
