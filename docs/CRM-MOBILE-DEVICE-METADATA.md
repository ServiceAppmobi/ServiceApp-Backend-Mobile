# CRM mobile device metadata

The mobile clients send OS and installed-app versions through the authenticated
`POST /api/Notifications/RegisterOrUpdateDevice` request. The API updates the
related row in the Dataverse **Contact** table.

## Contact columns

The API locates the Contact columns by their exact display names from the Contact
form. It does not hard-code a publisher prefix or assume the logical column names.

| Contact display name | Required Dataverse type | Value written |
|---|---|---|
| Mobile OS | Single-line Text **or** Choice | `Android` / `iOS` (for Choice, the option label is resolved from metadata) |
| OS version | Single-line Text | OS version reported by the device |
| ServiceApp version | Single-line Text | App version reported by the client |

The display names must match exactly, including spaces and capitalization as shown
in the form. Publish the Contact table customizations after creating or renaming
the columns. If a column is missing, duplicated by display name, or has an
unsupported type, the API reports a clear CRM metadata error rather than writing
to an unrelated column.

## Request contract

Android and iOS send these optional JSON properties during the existing device
registration call:

- `operatingSystemVersion`: Android `Build.VERSION.RELEASE` or iOS `UIDevice.current.systemVersion`.
- `serviceAppVersion`: Android `BuildConfig.VERSION_NAME` or iOS `CFBundleShortVersionString`.

The existing `platform`, `deviceId`, `handle`, and `isActive` properties remain
unchanged. Older clients that do not send the two version properties remain
compatible; the Mobile OS column is still updated.

## Update behavior

- Only an active device registration updates the Contact summary.
- The existing per-device `new_urzadzenia` records are preserved.
- Empty version values do not erase previously stored versions.
- The Contact summary represents the most recently registered active device.
- The API reads Contact attribute metadata at registration time and maps display
  labels to their actual Dataverse logical names.
