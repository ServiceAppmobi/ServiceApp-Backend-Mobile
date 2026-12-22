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

## Confirmed Android-consumed gaps

These are not merely legacy endpoints: the current Android repository still calls them.

| Legacy contract | Current Android caller | .NET 10 API status |
|---|---|---|
| `GET /api/Account/GetApartmentsList` | `HomeApi.getApartmentList()` | Missing |
| `GET /api/Account/GetHomeScreenData?apartmentId=...` | `HomeApi.getHomeScreenData(apartmentId)` | Missing |
| `POST /api/Account/GoogleLogin` | `SocialApiService.signInWithGoogle()` | Missing |
| `POST /api/Account/FacebookLogin` | `SocialApiService.signInWithFacebook()` | Missing |

The two home endpoints feed the Android home screen's apartment selector, balance, due date and recent payments. They must be ported with the existing CRM relationships and response models before claiming full Android parity.

## Additional contract discrepancy to resolve

- Legacy `GET /api/Account/GetUserDataByPhone?phoneNumber=...&smsCode=...` returned a `UserProfileWithToken`, including the issued access token and username. The current .NET 10 implementation returns a profile object only. This is a confirmed Android registration regression: `PhoneActivateView` reads `response.accessToken` and `response.userName`, then uses the access token on the next registration screen. Restore the token-bearing response and add a compatibility test before calling registration parity complete.

## Stripe SetupIntent verification boundary

- Route registration and authentication are now covered by `CreateSetupIntent_RouteExistsAndRequiresAuthentication`.
- This test does not perform a live Stripe API call and does not prove that the configured Stripe secret, publishable key, ephemeral-key API version, or PaymentSheet confirmation works end-to-end.
- Do not use a live Stripe key for automated SetupIntent creation. Add an isolated Stripe sandbox/test key and run an end-to-end test before marking this blocker fully closed.

## Completion rule

Do not mark the legacy API migration complete until the four Android-consumed missing endpoints above are implemented and covered by compatibility tests, and the registration response discrepancy has been resolved. Physical-device validation remains a separate final step.
