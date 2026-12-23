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

Compatibility tests were added for route presence, authentication on the apartment endpoints, rejection of missing social tokens, and the legacy JSON response fields. The Google audience defaults to the legacy public mobile client ID; Facebook uses the legacy public mobile app ID. The Facebook app secret must be supplied only through server-side configuration (`Facebook:AppSecret` or `FacebookSecret`) and must never be embedded in Android or source control. Read-only inspection of `serviceapp/net10/mobile-api/config` confirmed that no Facebook app secret is currently configured, so Facebook login intentionally fails closed with HTTP 503 until the owner adds it to the existing secret. GitHub Actions .NET 10 build and **24/24 tests passed** on commit `4e2c2e074fc41995f8c6071bb3402c5b148e599a`, including the fail-closed Facebook configuration test.

### Facebook secret configuration re-check (2026-12-23)

A fresh read-only AWS Secrets Manager inspection in `eu-west-2` confirmed that the account currently has exactly one secret, `serviceapp/net10/mobile-api/config`. Its JSON contains no key with “facebook” in its name. No secret values were copied to GitHub, printed, or changed. The required Facebook app secret is not available in the connected AWS account and cannot be safely generated or inferred. Once the owner obtains the secret from the correct Meta developer app, add it to this existing secret as `FacebookSecret` (or `Facebook__AppSecret` if using the hierarchical configuration key), preserving every existing JSON property. Do not create another secret, expose the value in chat, or commit it to source control. A runtime restart/deployment would be required for the running service to load a changed secret; no deployment is authorized by this migration task.

## Registration response parity

- `GET /api/Account/GetUserDataByPhone?phoneNumber=...&smsCode=...` now returns the profile with `accessToken` and `userName`, as required by Android `PhoneActivateView`.

## Remaining Android route requiring the original file-service implementation

A broader scan of the current Android Retrofit interfaces found two additional calls that are not present in the new API:
- `GET /api/file/getall` — returns file records (`name`, `url`, `lastModified`).
- `POST /api/file/DownloadFile` — accepts the file URL as a JSON string and streams the downloaded file bytes.

The Android implementation confirms that the client displays the returned name/date and sends the record URL back to the API for download. It does not establish the authoritative storage provider, tenant/folder scope, ownership rules, or the allowed URL hosts. These routes are not present in the available legacy source repository `ServiceAppmobi/ServiceApp-Backend` (its API controller directory has no file controller), and the placeholder `2026.10.10-WebService` repository has no source. The organization's accessible repositories were searched for the route names, FileManager identifiers, SharePoint/DriveItem references and file metadata fields; no original service implementation was found. The AWS configuration does contain SharePoint-related configuration fields, but that alone does not prove that these Android endpoints use SharePoint or establish the correct library/folder and authorization semantics.

Do not implement a guessed proxy or accept arbitrary URLs; that could create an SSRF vulnerability or expose private files. To finish this feature safely, the owner must provide the original File Manager controller/repository, the actual legacy service repository, or the authoritative SharePoint library/folder and access rules. Then port it with authenticated user scoping, strict host/path allow-listing, and tests for cross-user access denial and invalid URLs.

## Stripe SetupIntent verification boundary

- Route registration and authentication are now covered by `CreateSetupIntent_RouteExistsAndRequiresAuthentication`.
- This test does not perform a live Stripe API call and does not prove that the configured Stripe secret, publishable key, ephemeral-key API version, or PaymentSheet confirmation works end-to-end.
- Do not use a live Stripe key for automated SetupIntent creation. Add an isolated Stripe sandbox/test key and run an end-to-end test before marking this blocker fully closed.

## Completion rule

Do not mark the legacy API migration complete until the four Android-consumed missing endpoints above are implemented and covered by compatibility tests, and the registration response discrepancy has been resolved. Physical-device validation remains a separate final step.


## File Manager / Presupuesto / AI Receptionist — clarified SharePoint requirement (2026-12-23)

The owner confirmed that the central CRM already manages contact documents through SharePoint, and that the mobile applications and AI Receptionist must reuse that same contact-specific SharePoint location and CRM integration rather than introducing a separate storage system.

The three application features must be isolated from one another at the storage and API-query level:

| Feature | Allowed content | Visibility |
|---|---|---|
| File Manager | General contact files ("all files" within the File Manager category) | Only File Manager items |
| Presupuesto | Generated/issued PDF documents | Only Presupuesto PDFs |
| AI Receptionist | Call recordings and transcripts | Only AI Receptionist recordings/transcripts |

A file created by one feature must never appear in either of the other feature lists. Each operation must resolve the authenticated user's CRM contact and that contact's existing CRM SharePoint document location server-side. The client must not submit an arbitrary SharePoint URL, drive ID, folder path, contact ID, or storage category as an authority. The server must enforce category scope, contact ownership, MIME/content rules (PDF-only for Presupuesto; approved audio and transcript formats for AI Receptionist), and per-feature list/download/delete permissions.

### Discovery and implementation boundary

- The AWS application secret contains the SharePoint app-credential settings `SharePoint__TenantId`, `SharePoint__ClientId`, `SharePoint__ClientSecret`, and `SharePoint__DriveId`. Secret values were not exposed.
- The connected SharePoint user session exposes a site named `PropertiesPlatform` at `/sites/PropertiesPlatform2`, including a document library named `Documents`. A read-only comparison confirmed that the application's configured `SharePoint__DriveId` does **not** match any drive returned for that site. Therefore this connected-user site/library is not verified as the application's configured CRM document library and must not be used as the production destination.
- SharePoint search did not return authoritative Presupuesto or AI Receptionist contact-folder paths. Search results alone do not reveal the CRM `sharepointdocumentlocation` relationship or its folder hierarchy.
- The legacy `ServiceApp-Backend` repository contains an older iZarzadca/PropertiesPlatform application and a retired Canadian API host in its Web.config. It is not to be used as the new ServiceApp production backend or as authority for the current contact-folder layout.
- Do not create folders in SharePoint, move existing files, or change CRM/SharePoint data until the exact contact document-location resolution used by the current CRM is identified. Do not invent a folder path or create a parallel library.
- Next implementation step: use the existing Dataverse CRM connection to resolve the authenticated contact's existing `sharepointdocumentlocation` record (and parent chain) and the configured Graph drive ID. Confirm the location belongs to that contact, then implement the three isolated category folders beneath that contact's existing CRM SharePoint location (or reuse already-existing equivalent folders if the CRM has them). Preserve the CRM's current contact root and permissions. Add tests proving cross-contact denial, cross-category isolation, PDF-only Presupuesto, audio/transcript-only AI Receptionist, and safe filename/path handling.

- The connected SharePoint account exposes the site `PropertiesPlatform` at `/sites/PropertiesPlatform2` and a document library named `Documents`. This is a useful discovery lead, but it has not yet been proven to be the exact CRM document library/contact-root mapping used by the production CRM.
- The available SharePoint search did not return authoritative Presupuesto or AI Receptionist contact-folder paths. Search results alone do not reveal the CRM `sharepointdocumentlocation` relationship or its folder hierarchy.
- The legacy `ServiceApp-Backend` repository contains an older iZarzadca/PropertiesPlatform application and a retired Canadian API host in its Web.config. It is not to be used as the new ServiceApp production backend or as authority for the current contact-folder layout.
- Do not create folders in SharePoint, move existing files, or change CRM/SharePoint data until the exact contact document-location resolution used by the current CRM is identified. Do not invent a folder path or create a parallel library.
- Next implementation step: trace the current CRM integration and its Dynamics document-location records, then implement the three isolated category folders beneath each contact's existing CRM SharePoint location (or reuse already-existing equivalent folders if the CRM has them). Preserve the CRM's current contact root and permissions. Add tests proving cross-contact denial, cross-category isolation, PDF-only Presupuesto, audio/transcript-only AI Receptionist, and safe filename/path handling.

This clarification supersedes the earlier uncertainty about the storage provider: SharePoint is confirmed. The remaining unknown is the authoritative CRM contact-folder mapping and the exact existing category folder names/paths. No production service, CRM data, SharePoint files, iOS code, or Stripe backend was modified.


## SharePoint contact documents — implementation added (2026-12-23)

Implemented in the .NET 10 mobile API branch (not deployed):

- `ContactDocumentService` uses the existing Dynamics CRM `sharepointdocumentlocation` relationship to resolve the authenticated contact's folder. It refuses missing or ambiguous mappings and follows the CRM parent-location chain; it does not accept a client-supplied contact ID, drive ID, SharePoint URL, or folder path.
- Uses the existing application configuration keys `SharePoint__TenantId`, `SharePoint__ClientId`, `SharePoint__ClientSecret`, and `SharePoint__DriveId` to obtain a Microsoft Graph app-only token and access the configured drive.
- Lazily creates three separate child folders under the CRM contact folder: `File Manager`, `Presupuesto`, and `AI Receptionist`. Listing, download, and deletion are constrained to direct children of the selected category folder, preventing cross-category reads or deletes.
- File Manager retains Android's `GET /api/file/getall` and `POST /api/file/DownloadFile` contracts. Its `url` field is now a server-issued opaque `itemId/fileName` token (not a remote URL); this preserves the Android client's filename/extension handling while preventing arbitrary URL fetching.
- Added authenticated upload/list/download/delete endpoints for all three categories. Presupuesto accepts PDF only. AI Receptionist accepts supported audio formats and text/transcript formats. General File Manager uploads reject executable/script/HTML extensions. Upload limit is 25 MB.
- AI Receptionist live call transcripts are now additionally archived as UTF-8 text files in the AI Receptionist category when the tenant owner can be mapped to an existing CRM contact through the account details repository. Failure to archive does not interrupt call completion or billing.
- Added tests for category folder separation, file-type policies, and authentication on all three document-list endpoints. GitHub Actions CI passed on commit `209f251302a8b7001471652e4902b9fe01559573`; later commits adding transcript archiving and pagination are awaiting their own CI result at the time of this note.

### Remaining blockers before production use

1. **Production SharePoint app access and CRM folder mapping are not yet runtime-verified.** The current connected-user SharePoint site/library does not match the configured AWS drive ID. The service uses the configured app drive and the CRM contact location, but a successful app-only Graph call and the exact CRM path must be verified in a safe non-production or read-only test before rollout.
2. **Call audio recording is not generated by the current Gemini/Twilio WebSocket bridge.** The current bridge captures transcript text but does not start or retrieve a Twilio recording. Do not silently enable recording: caller notice/consent and applicable retention rules must be verified first. Existing recording assets can be archived once a trusted recording source/URL is supplied by the existing call workflow.
3. No files/folders have been created in SharePoint by this code yet. Category folders are created only on the first successful upload after deployment; list operations do not create them.
4. No production service, CRM records, SharePoint files, iOS code, Stripe backend, or deployment configuration was changed. Do not merge/deploy this branch until runtime integration checks and the recording-consent decision are complete.


## Automatic SharePoint folder provisioning per CRM contact (2026-12-23)

Added to the mobile API branch:

- On successful creation of a new CRM contact in both customer and service-provider registration, the API calls `EnsureContactFoldersAsync`.
- The provisioner is idempotent. It first checks the active CRM `sharepointdocumentlocation` for the contact. If absent, it creates the CRM Contacts root location and a deterministic contact folder named `Contact-{contact GUID without separators}`, then creates three independent child folders:
  - `File Manager`
  - `Presupuesto`
  - `AI Receptionist`
- The CRM document-location records are created with the correct polymorphic `parentsiteorlocation` and `regardingobjectid` references, so Dynamics CRM and the mobile API use the same contact document location rather than unrelated storage.
- The configured Graph drive is checked against the CRM SharePoint site's `absoluteurl` before folder creation. If host/path do not match, provisioning fails closed and does not create folders in the wrong SharePoint site.
- Existing contacts are provisioned idempotently when they first access any document category; this repairs missing contact folders and ensures all three category folders exist. New registrations attempt provisioning immediately. A temporary SharePoint failure does not roll back CRM registration; it is logged and retried on the first document API access.
- Added tests for deterministic non-PII folder names and exactly three distinct category names.

No bulk scan of every historical CRM contact is automatically run at application startup. This avoids an unbounded production write operation; existing contacts are provisioned on first document access. A separately authorized backfill can be added if a one-time migration of every historical contact is required.
