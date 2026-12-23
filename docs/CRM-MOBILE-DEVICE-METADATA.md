# CRM mobile device metadata

This change adds client telemetry to the authenticated `POST /api/Notifications/RegisterOrUpdateDevice` request and syncs it to the related Dataverse Contact.

## Contact columns to create manually

Create these three columns on the **Contact** table in the same Dataverse environment used by ServiceApp:

| Display name | Logical name | Dataverse type | Values / limit |
|---|---|---|---|
| Mobile OS | `new_mobilos` | Choice | Android = `100000001`; iOS = `100000000` |
| Mobile OS version | `new_wersjasystemu` | Text (single line) | Maximum 100 characters |
| Installed ServiceApp version | `new_wersjaserviceapp` | Text (single line) | Maximum 100 characters |

The Choice numeric values must match exactly. Keep the logical names exactly as written, including the `new_` prefix.

## Request contract

Android and iOS send these optional JSON properties during the existing device registration call:

- `operatingSystemVersion`: Android `Build.VERSION.RELEASE` or iOS `UIDevice.current.systemVersion`.
- `serviceAppVersion`: Android `BuildConfig.VERSION_NAME` or iOS `CFBundleShortVersionString`.

The existing `platform`, `deviceId`, `handle`, and `isActive` properties remain unchanged. Older clients that do not send the two new properties remain compatible.

## Update behavior

- Only an active device registration updates the Contact summary.
- The existing per-device `new_urzadzenia` records are preserved; the new Contact columns are a summary of the most recently registered active device.
- Empty version values do not erase a previously stored version.
- Until the custom Contact columns are created, the API tolerates only the Dataverse “missing custom attribute” error for these exact fields. Other CRM errors are not suppressed.
- When only some columns have been created, the API retries the individual field updates so the available columns can still be populated.

## Verification after the columns are created

1. Publish the Dataverse Contact table customizations.
2. Install a build containing the Android or iOS client change and sign in.
3. Trigger device registration (sign-in / app activation with push token available).
4. Confirm the Contact has Mobile OS, Mobile OS version, and Installed ServiceApp version populated.
5. Repeat on the other platform and confirm the Contact summary reflects the last active device.
