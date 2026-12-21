using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace RoyalApps.Areas.api.Receptionist
{
    public class ReceptionistConfigDto
    {
        [JsonProperty("business_name")]
        public string BusinessName { get; set; }

        [JsonProperty("receptionist_name")]
        public string ReceptionistName { get; set; }

        [JsonProperty("greeting_style")]
        public string GreetingStyle { get; set; }

        [JsonProperty("greeting_text")]
        public string GreetingText { get; set; }

        [JsonProperty("owner_name")]
        public string OwnerName { get; set; }

        [JsonProperty("services_text")]
        public string ServicesText { get; set; }

        [JsonProperty("pricing_text")]
        public string PricingText { get; set; }

        [JsonProperty("hours_text")]
        public string HoursText { get; set; }

        [JsonProperty("facts_text")]
        public string FactsText { get; set; }

        [JsonProperty("transfer_number")]
        public string TransferNumber { get; set; }

        [JsonProperty("booking_enabled")]
        public bool BookingEnabled { get; set; }

        // Natural Gemini 4 Live voice & behavior fields (iOS + Android)
        [JsonProperty("voice_name")]
        public string VoiceName { get; set; }

        [JsonProperty("voice_language")]
        public string VoiceLanguage { get; set; }

        [JsonProperty("speaking_style")]
        public string SpeakingStyle { get; set; }

        [JsonProperty("mode")]
        public string Mode { get; set; } // "manual" | "auto" | "calendar"

        [JsonProperty("ring_delay_seconds")]
        public int RingDelaySeconds { get; set; }

        [JsonProperty("visit_duration_minutes")]
        public int VisitDurationMinutes { get; set; }

        [JsonProperty("accepted_languages")]
        public string AcceptedLanguages { get; set; }

        [JsonProperty("sms_confirmation")]
        public bool SmsConfirmation { get; set; }

        [JsonProperty("whatsapp_summaries")]
        public bool WhatsappSummaries { get; set; }

        [JsonProperty("push_notifications")]
        public bool PushNotifications { get; set; }

        public static ReceptionistConfigDto CreateDefault()
        {
            return new ReceptionistConfigDto
            {
                BusinessName = "ServiceApp",
                ReceptionistName = "Sofia",
                GreetingStyle = "company",
                // Empty = owner has not written a greeting; the standard
                // greeting is used and names no company or service.
                GreetingText = "",
                OwnerName = "",
                ServicesText = "Consultation, Visit",
                PricingText = "Consultation: R$150; Visit: R$800",
                HoursText = "Mon-Fri 09:00-18:00",
                FactsText = "",
                TransferNumber = "",
                BookingEnabled = false,
                VoiceName = "Aoede",
                VoiceLanguage = "pt-BR",
                SpeakingStyle = "warm_natural",
                Mode = "manual",
                RingDelaySeconds = 15,
                VisitDurationMinutes = 60,
                AcceptedLanguages = "pt,es,en",
                SmsConfirmation = true,
                WhatsappSummaries = true,
                PushNotifications = true
            };
        }
    }

    public class ReceptionistPhoneDto
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("phone_number")]
        public string PhoneNumber { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }

        [JsonProperty("status")]
        public string Status { get; set; }
    }

    public class ReceptionistTenantInfoDto
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("api_key")]
        public string ApiKey { get; set; }

        [JsonProperty("config")]
        public ReceptionistConfigDto Config { get; set; }

        [JsonProperty("phones")]
        public List<ReceptionistPhoneDto> Phones { get; set; }
    }

    public class ReceptionistProvisionRequest
    {
        [JsonProperty("user_id")]
        public string UserId { get; set; }

        [JsonProperty("email")]
        public string Email { get; set; }

        [JsonProperty("business_name")]
        public string BusinessName { get; set; }

        [JsonProperty("owner_name")]
        public string OwnerName { get; set; }

        [JsonProperty("phone")]
        public string Phone { get; set; }

        [JsonProperty("language")]
        public string Language { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }
    }

    public class ReceptionistTranscriptLineDto
    {
        [JsonProperty("speaker")]
        public string Speaker { get; set; }

        [JsonProperty("role")]
        public string Role { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; }
    }

    public class ReceptionistCallDto
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("service")]
        public string Service { get; set; }

        [JsonProperty("time")]
        public string Time { get; set; }

        [JsonProperty("dateLabel")]
        public string DateLabel { get; set; }

        [JsonProperty("status")]
        public string Status { get; set; } // "answered" | "missed" | "callback"

        [JsonProperty("phone")]
        public string Phone { get; set; }

        [JsonProperty("duration")]
        public string Duration { get; set; }

        [JsonProperty("summary")]
        public string Summary { get; set; }

        [JsonProperty("calendar_note")]
        public string CalendarNote { get; set; }

        [JsonProperty("recording_url")]
        public string RecordingUrl { get; set; }

        [JsonProperty("transcript")]
        public List<ReceptionistTranscriptLineDto> Transcript { get; set; }
    }

    public class ReceptionistUpdateCallStatusRequest
    {
        [JsonProperty("status")]
        public string Status { get; set; }
    }

    public class ReceptionistBookingDto
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("caller_name")]
        public string CallerName { get; set; }

        [JsonProperty("caller_phone")]
        public string CallerPhone { get; set; }

        [JsonProperty("caller_email")]
        public string CallerEmail { get; set; }

        [JsonProperty("starts_at")]
        public string StartsAt { get; set; }

        [JsonProperty("mode")]
        public string Mode { get; set; }

        [JsonProperty("status")]
        public string Status { get; set; }

        [JsonProperty("notes")]
        public string Notes { get; set; }
    }

    public class ReceptionistForwardingDto
    {
        [JsonProperty("forwarding_number")]
        public string ForwardingNumber { get; set; }

        [JsonProperty("code_when_no_answer")]
        public string CodeWhenNoAnswer { get; set; }

        [JsonProperty("code_always")]
        public string CodeAlways { get; set; }

        [JsonProperty("disable_code")]
        public string DisableCode { get; set; }
    }

    public class ReceptionistPlanDto
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("price_brl")]
        public int PriceBrl { get; set; }

        [JsonProperty("minutes")]
        public int Minutes { get; set; }

        // Existing live Stripe recurring Price (non-secret). Monthly interval.
        [JsonProperty("stripe_price_id")]
        public string StripePriceId { get; set; }

        [JsonProperty("interval")]
        public string Interval { get; set; }

        // Country/currency-aware catalog (all Receptionist countries).
        // Country is the requested ISO country; Region is the pricing region it maps to.
        [JsonProperty("country")]
        public string Country { get; set; }

        [JsonProperty("region")]
        public string Region { get; set; }

        // Stripe tier name: "starter" | "pro" | "scale" (Id "business" == tier "scale").
        [JsonProperty("tier")]
        public string Tier { get; set; }

        [JsonProperty("currency")]
        public string Currency { get; set; }

        // Major units charged monthly (e.g. 97 for R$97, 24900 for CLP 24,900).
        [JsonProperty("amount")]
        public decimal Amount { get; set; }

        // Minor units charged by Stripe for this price (CLP is zero-decimal:
        // AmountMinor == Amount there; elsewhere AmountMinor == Amount * 100).
        [JsonProperty("amount_minor")]
        public long AmountMinor { get; set; }

        // Alias of StripePriceId under the name newer clients expect.
        [JsonProperty("priceId")]
        public string PriceId
        {
            get { return StripePriceId; }
            set { StripePriceId = value; }
        }

        // Receptionist language options offered in this region (ISO 639-1).
        [JsonProperty("languages")]
        public List<string> Languages { get; set; }
    }

    public class ReceptionistUsageDto
    {
        [JsonProperty("allowed")]
        public bool Allowed { get; set; }

        [JsonProperty("reason")]
        public string Reason { get; set; }

        [JsonProperty("plan")]
        public string Plan { get; set; }

        [JsonProperty("minutes_used")]
        public int MinutesUsed { get; set; }

        [JsonProperty("minutes_left")]
        public int MinutesLeft { get; set; }

        [JsonProperty("upgraded")]
        public bool Upgraded { get; set; }

        [JsonProperty("payment_failed")]
        public bool PaymentFailed { get; set; }

        [JsonProperty("subscription_status")]
        public string SubscriptionStatus { get; set; }

        [JsonProperty("paid_until_utc")]
        public DateTime? PaidUntilUtc { get; set; }

        [JsonProperty("cancel_at_period_end")]
        public bool CancelAtPeriodEnd { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }

        [JsonProperty("region")]
        public string Region { get; set; }
    }

    public class ReceptionistVoiceOptionDto
    {
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("gender")]
        public string Gender { get; set; }

        [JsonProperty("style")]
        public string Style { get; set; }

        [JsonProperty("languages")]
        public List<string> Languages { get; set; }
    }

    public class ReceptionistLiveTokenResponse
    {
        [JsonProperty("token")]
        public string Token { get; set; }

        [JsonProperty("model")]
        public string Model { get; set; }

        [JsonProperty("voice_name")]
        public string VoiceName { get; set; }

        [JsonProperty("voice_language")]
        public string VoiceLanguage { get; set; }

        [JsonProperty("websocket_url")]
        public string WebSocketUrl { get; set; }

        [JsonProperty("system_instruction")]
        public string SystemInstruction { get; set; }

        [JsonProperty("expires_at")]
        public string ExpiresAt { get; set; }
    }

    public class ReceptionistVoicePreviewRequest
    {
        [JsonProperty("voice_name")]
        public string VoiceName { get; set; }

        [JsonProperty("language")]
        public string Language { get; set; }

        [JsonProperty("text")]
        public string Text { get; set; }
    }

    public class ReceptionistPushTokenRequest
    {
        [JsonProperty("token")]
        public string Token { get; set; }

        [JsonProperty("platform")]
        public string Platform { get; set; } // "ios" | "android"
    }

    public class ReceptionistCheckoutRequest
    {
        [JsonProperty("plan")]
        public string Plan { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }

        [JsonProperty("email")]
        public string Email { get; set; }
    }

    public class ReceptionistPixRequest
    {
        [JsonProperty("plan")]
        public string Plan { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }

        [JsonProperty("payerName")]
        public string PayerName { get; set; }

        [JsonProperty("payerEmail")]
        public string PayerEmail { get; set; }

        [JsonProperty("taxId")]
        public string TaxId { get; set; }
    }

    public class ReceptionistVerifyPaymentRequest
    {
        [JsonProperty("paymentIntentId")]
        public string PaymentIntentId { get; set; }

        [JsonProperty("subscriptionId")]
        public string SubscriptionId { get; set; }

        [JsonProperty("plan")]
        public string Plan { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }
    }

    public class ReceptionistTenantRecord
    {
        public string TenantId { get; set; }
        public string OwnerUserId { get; set; }
        public string ApiKey { get; set; }
        public string TwilioNumber { get; set; }
        public string PlanId { get; set; }
        public int MinutesUsed { get; set; }
        public int MinutesLimit { get; set; }
        public string StripeCustomerId { get; set; }
        public string StripeSubscriptionId { get; set; }
        public bool HasNativeOneOffPlan { get; set; }
        [JsonIgnore]
        public List<string> ProcessedStripePaymentIntentIds { get; set; } = new List<string>();
        public string StripePriceId { get; set; }
        public string Country { get; set; }
        public string Region { get; set; }
        public string SubscriptionStatus { get; set; }
        public DateTime? CurrentPeriodEndUtc { get; set; }
        public bool CancelAtPeriodEnd { get; set; }
        public bool PaymentFailed { get; set; }
        public string ApnsToken { get; set; }
        public string FcmToken { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? PaidUntilUtc { get; set; }
        public ReceptionistConfigDto Config { get; set; }

        public bool HasActiveEntitlement(DateTime utcNow)
        {
            if (string.IsNullOrWhiteSpace(PlanId)
                || string.Equals(PlanId, "free", StringComparison.OrdinalIgnoreCase)
                || PaymentFailed || MinutesUsed >= MinutesLimit)
                return false;

            var status = (SubscriptionStatus ?? string.Empty).Trim().ToLowerInvariant();
            if (status == "canceled" || status == "unpaid" || status == "incomplete"
                || status == "incomplete_expired" || status == "paused")
                return false;
            if (status == "past_due" || status == "active" || status == "trialing")
                return PaidUntilUtc.HasValue && PaidUntilUtc.Value > utcNow;

            // Unknown or missing Stripe states must fail closed. A plan name
            // without a verifiable paid-through date is not proof of payment.
            return false;
        }

        public bool CanApplyStripeSubscriptionEvent(string incomingSubscriptionId)
        {
            if (string.IsNullOrWhiteSpace(incomingSubscriptionId)) return true;

            // A live native one-off plan must not be overwritten by delayed
            // events from an older recurring subscription, even when this
            // tenant has never stored a recurring subscription ID.
            if (HasNativeOneOffPlan
                && !string.Equals(PlanId, "free", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(StripeSubscriptionId, incomingSubscriptionId, StringComparison.Ordinal))
                return false;

            if (string.IsNullOrWhiteSpace(StripeSubscriptionId)) return true;

            var status = (SubscriptionStatus ?? string.Empty).Trim().ToLowerInvariant();
            var subscriptionIsTerminal = status == "canceled" || status == "unpaid"
                || status == "incomplete_expired";
            if (string.Equals(StripeSubscriptionId, incomingSubscriptionId, StringComparison.Ordinal))
                return !subscriptionIsTerminal && !HasNativeOneOffPlan;

            var planWasDeprovisioned = string.Equals(PlanId, "free", StringComparison.OrdinalIgnoreCase);
            var currentMarkerIsOneOffPayment = StripeSubscriptionId.StartsWith("pi_", StringComparison.Ordinal);
            return subscriptionIsTerminal || planWasDeprovisioned || currentMarkerIsOneOffPayment || HasNativeOneOffPlan;
        }

        public bool TryMarkPaymentIntentApplied(string paymentIntentId)
        {
            if (string.IsNullOrWhiteSpace(paymentIntentId)) return false;
            if (ProcessedStripePaymentIntentIds == null)
                ProcessedStripePaymentIntentIds = new List<string>();
            if (ProcessedStripePaymentIntentIds.Contains(paymentIntentId, StringComparer.Ordinal)
                || (string.Equals(StripeSubscriptionId, paymentIntentId, StringComparison.Ordinal)
                    && paymentIntentId.StartsWith("pi_", StringComparison.Ordinal)))
                return false;

            // Persist every successful one-off PaymentIntent ID separately
            // from the current subscription ID so recurring cancellation keeps
            // targeting the actual Stripe subscription.
            ProcessedStripePaymentIntentIds.Add(paymentIntentId);
            HasNativeOneOffPlan = true;
            SubscriptionStatus = "active";
            CancelAtPeriodEnd = false;
            PaymentFailed = false;
            return true;
        }

        public void ApplyPaymentFailure(DateTime utcNow)
        {
            // A failed renewal does not remove already-paid access. Only mark
            // the tenant as payment-failed after the paid-through date expires.
            if (!PaidUntilUtc.HasValue || PaidUntilUtc.Value <= utcNow)
                PaymentFailed = true;
        }

        public bool IsDeprovisioningDue(DateTime utcNow)
        {
            if (string.Equals(PlanId, "free", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(SubscriptionStatus, "canceled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(SubscriptionStatus, "unpaid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(SubscriptionStatus, "incomplete_expired", StringComparison.OrdinalIgnoreCase))
                return true;
            // Expired paid periods must be swept even when a native one-off
            // plan has no Stripe recurring subscription or cancellation flag.
            if (!PaidUntilUtc.HasValue)
                return CancelAtPeriodEnd
                    || string.Equals(SubscriptionStatus, "past_due", StringComparison.OrdinalIgnoreCase);
            return PaidUntilUtc.Value <= utcNow;
        }

        public void ApplyDeprovisioning()
        {
            PlanId = "free";
            MinutesLimit = 15;
            PaymentFailed = string.Equals(SubscriptionStatus, "unpaid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(SubscriptionStatus, "past_due", StringComparison.OrdinalIgnoreCase);
            // Do not erase customer preferences or phone assignments. Runtime
            // entitlement checks block AI, booking, SMS and forwarding while
            // inactive; preserving configuration makes a later reactivation
            // seamless. TwilioNumber may be shared and is never released here.
            // Stripe identifiers and all call/booking history are retained.
        }
    }
}
