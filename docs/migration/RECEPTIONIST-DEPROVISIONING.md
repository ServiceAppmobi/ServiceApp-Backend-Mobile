# AI Receptionist subscription lifecycle and deprovisioning

Branch: `migration/legacy-parity-audit`

## Access policy

- A tenant with an active paid plan can use the receptionist while its paid-through date has not expired and its minute allowance remains.
- `past_due` is a grace state only when `PaidUntilUtc` is present and still in the future. Missing paid-through data fails closed.
- Stripe states `incomplete`, `incomplete_expired`, `unpaid`, `paused`, and `canceled` do not authorize AI calls.
- A scheduled cancellation (`cancel_at_period_end=true`) does not disable a still-paid tenant. Deprovisioning occurs at expiry, or immediately when Stripe reports a terminal cancellation.
- A successful new subscription/payment restores entitlement and clears payment failure state without erasing receptionist preferences.

## Deprovisioning controls in this branch

- A hosted worker checks due tenant records once per minute using the existing ReceptionistTenants store. It sweeps every expired paid-through period (including native one-off prepaid plans), terminal Stripe states, and scheduled/past-due records that have no verifiable paid-through date.
- The Twilio voice webhook rejects calls for tenants without entitlement; after expiry it does not forward to a paid destination.
- The live Gemini/Twilio bridge rechecks entitlement during a call, stops Gemini processing and attempts to complete the Twilio call when entitlement expires.
- SMS confirmation checks the same entitlement immediately before sending.
- Existing call, booking, billing, and customer configuration history is retained. The shared Twilio number and shared Gemini credentials are not revoked.
- Phone-number routing now requires exactly one tenant match. A shared ingress number can be resolved through a unique forwarded business number; ambiguous mappings fail closed rather than selecting the most recently updated tenant.

## Payment correctness fixes

- Native card and Checkout subscription purchases now reuse a tenant-bound Stripe Customer; Checkout propagates tenant/plan/country metadata onto the actual Stripe Subscription so invoice and subscription webhooks can map back to the correct tenant.
- The verification endpoint no longer activates a plan from a client-supplied plan name. It retrieves the supplied Stripe PaymentIntent or Subscription and checks status, tenant/customer binding, plan price, amount/currency, and paid-through date.
- Brazil PIX checkout creates a real BRL PIX PaymentIntent with payer identity and QR payload; access is granted only after Stripe reports success.
- Native one-off monthly plans are canceled locally at the already-paid period end; recurring Checkout subscriptions are canceled in Stripe at period end.
- Stripe webhook signatures remain fully verified, while typed API-version compatibility rejection is disabled because event bodies are processed as raw JSON and must accept the legacy webhook API version.
- Successful one-off Stripe PaymentIntent IDs and the native-prepaid-plan marker are persisted in additive columns on the existing ReceptionistTenants table; redelivery cannot grant another free month even after a later subscription replaces the current Stripe subscription ID. Native prepaid plans cannot overlap a live recurring/prepaid plan, and old subscription events cannot cancel a newer prepaid plan.
- Successful PaymentIntent recovery restores the tenant's active state and clears the scheduled-cancellation flag.
- A failed payment no longer overwrites the customer's saved receptionist mode; access is controlled by entitlement instead.
- Invoice-paid events do not clear a Stripe-scheduled cancellation flag.

## Integration inventory and explicit limitations

This repository currently uses one shared configured Twilio sender number (`DefaultTwilioNumber`). Tenant provisioning assigns that shared number; there is no code path that purchases or allocates a dedicated Twilio IncomingPhoneNumber, and therefore no tenant-owned Twilio number SID that can safely be deleted. Deleting the shared sender number would break all tenants and is intentionally not attempted.

The repository currently contains:
- inbound Twilio voice + media stream handling;
- Twilio SMS confirmation sending;
- per-call Gemini websocket sessions using shared API credentials;
- SQL-backed receptionist bookings and call history.

The repository does **not** currently implement:
- outbound WhatsApp messaging or WhatsApp automation jobs;
- an external Google Calendar connection (the Google Calendar URL endpoint currently returns an empty URL);
- a Twilio number purchase/assignment/deletion workflow;
- a separate Gemini resource per tenant.

Those are not active paid integrations in this codebase, so there is no external subscription/resource to revoke for them yet. The saved feature flags remain intact for a future reactivation, but no unsupported external cleanup is claimed.

## Verification boundaries

Automated tests cover entitlement state transitions, cancellation grace periods, replay-safe one-off payment markers, unique/ambiguous phone routing, Stripe webhook signatures, and Twilio signature rejection. GitHub Actions build/test results are required before considering this branch ready.

No live Stripe or Twilio account action is performed by CI. Live sandbox verification still requires configured test credentials and a test Twilio number/webhook. Production is not deployed by this migration work.
