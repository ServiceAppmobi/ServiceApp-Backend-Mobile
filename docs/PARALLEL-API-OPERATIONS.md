# Parallel .NET 10 API — operational prerequisites

This branch is intentionally kept separate from the live service. Do not switch the ECS service until the checks below are complete.

## Firebase / Android promotion delivery

The API accepts the Firebase Admin service-account JSON from the configuration key `Firebase:ServiceAccountJson` (ECS environment/secret name: `Firebase__ServiceAccountJson`). The value must be the full service-account JSON for Firebase project `service-app-d0fbe`. Store it in AWS Secrets Manager; never commit it to this repository or put it in ordinary task-definition environment values.

The existing legacy Windows WebService has a valid service-account JSON under its application `App_Data/service-firebase.json`. The parallel ECS task currently does not have this credential. After the secret is created, add it as a Secrets Manager reference in a new task-definition revision and run a test task before changing the ECS service.

Until the secret is present and validated, the promotion policy correctly reports delivery unavailable and does not create a payment.

## Live Stripe promotion catalog verification

A read-only check of the connected live Stripe catalog found:
- Brazil: `Brazil - Divulgue meus serviços`, BRL 0.99, one-time, tax-inclusive.
- Mexico: `Mexico - Promociona mis servicios`, MXN 3.00, one-time, tax-inclusive.
- Poland: `Polska - Promocja usługi`, PLN 1.35, one-time, tax-exclusive; this API intentionally does not select it until the configured price is tax-inclusive.
- Philippines currently has an order-acceptance product, but no promotion product. No promotion product was found for Vietnam or Indonesia.
- USA and Canada promotion-named products currently have recurring prices, so they are excluded from one-time promotion checkout.

The API now resolves the localized Brazil/Mexico/Poland catalog names, selects only active one-time prices, and requires `tax_behavior=inclusive`. It keeps the existing generic `Service Promotion` + country unit-label convention as a fallback.

## iOS push delivery is a separate prerequisite

The current iOS registration code sends the raw APNs device token and the iOS project does not include Firebase Messaging or a bundled `GoogleService-Info.plist`. The .NET 10 promotion sender currently sends FCM messages, so it must not treat raw APNs tokens as FCM registration tokens.

Promotion audience selection therefore counts only active Android FCM registrations. iOS recipients are excluded rather than being charged for a notification the server cannot deliver.

To enable iOS promotion pushes, choose and configure one complete path:
- Firebase Messaging on iOS, including a registered iOS Firebase app, `GoogleService-Info.plist`, the Firebase Messaging SDK, and registration of the FCM token; or
- direct APNs delivery with an APNs authentication key (.p8), Key ID, Team ID, bundle ID, and production environment.

The old Windows configuration's APNs certificate file is only a 52-byte placeholder and its password is not configured; it is not usable as an APNs credential.

## CRM contract verification

The legacy WebService source was checked for the provider/order fields:
- Accepted orders: `new_zlecenieuslugi.new_firmaprzyjmujacazlecenie` must reference the provider account, `statuscode=1`, and `new_potwierdzenieprzyjeciazlecenia=true`.
- Pending offers: active `new_z` records link through `new_informacjawysanado` (provider account) and `new_informacjawysanadofirmid` (order), with `new_potwierdzenieprzyjecia` and the order's `new_rozpoczeta_platnosc` controlling the pending state.
- Provider search: account `businesstypecode=100000001`, joined to `new_swiadczona_usuga` by `accountid=new_klient`, with `new_swiadczona_usluga` equal to the requested service ID.

The new API now uses these legacy fields and relationships. An unverified `new_uslugodawca` fallback was removed. CRM reads were changed to page through results instead of silently truncating order/provider lists at 50/100/500 rows.

## SQL arrival-state storage

Arrival GPS updates use the existing `dbo.ServiceAppArrivalState` table in `izarzadcaprod2`; no new database or schema migration is required. The endpoint verifies that the authenticated provider owns an accepted, active order, rejects simulated/stale/low-accuracy fixes, and stores the latest fix in the existing JSON state row. SQL upsert syntax was smoke-tested inside a transaction that was rolled back.

## Client cutover is intentionally pending

The current iOS and Android builds still use the legacy EU API host `api-mobile-eu.propertiesplatform.com`. This PR does not change either client or switch DNS/traffic. The iOS repository also contains an unused Canada URL constant; it is not used as a target for this migration. The intended parallel API host is `api.serviceapp.mobi`, and client cutover must wait for endpoint parity, credentials, and end-to-end validation.

## Current production boundary

- ECS service remains on task definition revision 10.
- Revision 11 was registered only to remove the obsolete Braintree environment variable; the service was not updated.
- No production traffic was switched.
- Braintree code and package references are removed from this branch. Stripe remains the active payment integration.
