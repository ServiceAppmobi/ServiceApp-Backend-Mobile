using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Stripe;
using AccountType = RoyalApps.Areas.api.Models.AccountModel.AccountType;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;

namespace RoyalApps.Areas.API;

public class PaymentController : ApiControllerBase
{
    private readonly IPaymentRepository _paymentRepository;
    private readonly IAccountRepository _accountRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly IServiceRepository _serviceRepository;
    private readonly IProviderOrderRepository _providerRepository;
    private readonly INotificationsRepository _notificationsRepository;
    private readonly IConfiguration _configuration;

    public PaymentController(
        IPaymentRepository paymentRepository,
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        IServiceRepository serviceRepository,
        IProviderOrderRepository providerRepository,
        INotificationsRepository notificationsRepository,
        IConfiguration configuration)
    {
        _paymentRepository = paymentRepository;
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _serviceRepository = serviceRepository;
        _providerRepository = providerRepository;
        _notificationsRepository = notificationsRepository;
        _configuration = configuration;
    }

    private bool TryGetProviderContact(out Guid contactId)
    {
        contactId = Guid.Empty;
        var details = _userDetailsRepository.GetByUserId(UserId);
        return details != null && Guid.TryParse(details.UserIdCrm, out contactId) && contactId != Guid.Empty;
    }

    private async Task<string> EnsureStripeCustomerAsync(Guid contactId, CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (!string.IsNullOrWhiteSpace(details?.StripeCustomerId))
            return details.StripeCustomerId;

        var customerId = await _accountRepository.AddUserToStripeAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return null;

        _userDetailsRepository.SetStripeCustomerId(UserId, customerId);
        return customerId;
    }

    private IActionResult AcceptanceStateError(AcceptanceOrderState state, Guid orderId)
    {
        if (state == null || !state.Found || !state.BelongsToProvider)
            return NotFound(new { status = "not_found", accepted = false, paid = false, orderId, message = "Order not found for this provider." });
        if (state.IsUnavailable || state.IsInactive)
            return Conflict(new { status = "unavailable", accepted = false, paid = false, orderId, message = "This order is no longer available for this provider." });
        return null;
    }

    private object AcceptedResponse(Guid orderId, bool pix = false) => new
    {
        paymentRequired = false,
        status = pix ? "paid" : "accepted",
        accepted = true,
        paid = true,
        orderId
    };

    private IActionResult AcceptAfterVerifiedPayment(Guid providerId, Guid orderId, bool pix = false)
    {
        var accepted = _providerRepository.AcceptOrder(providerId, orderId);
        if (accepted == null || !accepted.IsSuccess)
        {
            var state = _providerRepository.GetAcceptanceState(providerId, orderId);
            if (state?.AlreadyAccepted == true)
                return Ok(AcceptedResponse(orderId, pix));
            return Conflict(new { status = "accept_failed", accepted = false, paid = false, orderId, message = accepted?.ErrorMessage?.Message ?? "The order could not be accepted." });
        }

        // AcceptOrder records the provider's acceptance/payment-start state.
        // MarkOrderAsPaid is called only after Stripe verification succeeded.
        var paid = _providerRepository.MarkOrderAsPaid(providerId, orderId);
        if (paid == null || !paid.IsSuccess)
            return Conflict(new { status = "accept_failed", accepted = false, paid = false, orderId, message = paid?.ErrorMessage?.Message ?? "The order payment could not be completed." });

        return Ok(AcceptedResponse(orderId, pix));
    }

    private string AcceptanceExceptionMessage(Exception ex) =>
        ex is StripeException && !string.IsNullOrWhiteSpace(ex.Message)
            ? ex.Message
            : "Could not process the acceptance payment. Please try again.";

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/create-payment-intent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] BeginPaymentRequest request, CancellationToken ct)
    {
        if (request?.OrderId == null || request.OrderId == Guid.Empty || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var orderId = request.OrderId.Value;
        var state = _providerRepository.GetAcceptanceState(providerId, orderId);
        if (state.AlreadyAccepted)
            return Ok(AcceptedResponse(orderId));
        var stateError = AcceptanceStateError(state, orderId);
        if (stateError != null)
            return stateError;

        if (!state.PaymentRequired)
            return AcceptAfterVerifiedPayment(providerId, orderId);

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = "Could not create a Stripe customer for this account." });

        var intent = await _paymentRepository.CreateAcceptancePaymentIntentAsync(customerId, providerId, orderId, state.CountryName, ct);
        string ephemeralKey = string.Empty;
        try { ephemeralKey = await _paymentRepository.CreateEphemeralKeyAsync(customerId, ct); }
        catch (StripeException) { }

        return Ok(new
        {
            paymentRequired = true,
            status = "pending_payment",
            accepted = false,
            paid = false,
            orderId,
            acceptanceId = intent.Id,
            paymentIntentId = intent.Id,
            clientSecret = intent.ClientSecret,
            publishableKey = _configuration["AppSettings:StripePublishableKey"] ?? _configuration["Stripe:PublishableKey"] ?? _configuration["StripePublishableKey"],
            currency = (intent.Currency ?? string.Empty).ToUpperInvariant(),
            totalAmountMinor = intent.Amount,
            amountCents = intent.Amount,
            amount = intent.Amount,
            customerId,
            ephemeralKey,
            ephemeralKeySecret = ephemeralKey,
            customer = new { id = customerId, ephemeralKeySecret = ephemeralKey }
        });
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/use-payment-intent/{paymentIntentId}")]
    public async Task<IActionResult> UsePaymentIntent([FromRoute] string paymentIntentId, [FromQuery] Guid orderId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId) || orderId == Guid.Empty)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (!TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var state = _providerRepository.GetAcceptanceState(providerId, orderId);
        if (!state.Found || !state.BelongsToProvider || state.IsUnavailable || state.IsInactive)
            return NotFound(new { status = "not_found", message = "Order not found for this provider or no longer available." });
        if (!state.PaymentRequired)
            return BadRequest(new { status = "not_required", message = "No acceptance fee is required for this order." });

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "Could not create a Stripe customer for this account." });

        var result = await _paymentRepository.CreateAndConfirmPaymentIntentAsync(
            customerId, providerId, orderId, state.CountryName, paymentIntentId, ct);
        return Ok(result);
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-checkout")]
    public async Task<IActionResult> CreatePromotionCheckout([FromBody] PromotionCheckoutRequest request, CancellationToken ct)
    {
        if (request == null || request.ServiceId == Guid.Empty || request.RecipientCount < 10 ||
            request.RecipientCount > 1000 || request.ExpectedTotalAmountMinor <= 0 ||
            string.IsNullOrWhiteSpace(request.ExpectedCurrency) ||
            string.IsNullOrWhiteSpace(request.IdempotencyKey) ||
            !Guid.TryParse(request.IdempotencyKey, out var campaignGuid) ||
            !request.ExpectedPaymentRequired)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        if (!TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        if (!_serviceRepository.ProviderOffersService(providerId, request.ServiceId))
            return ErrorResponse(CommonConsts.E113, HttpStatusCode.BadRequest);

        if (!_notificationsRepository.IsServicePromotionPushConfigured())
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "delivery_unavailable",
                paymentAvailable = false,
                message = "Promotion notifications are not configured. No payment has been created."
            });

        var profile = _accountRepository.GetUserData(providerId, Culture);
        if (profile == null || string.IsNullOrWhiteSpace(profile.Country))
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);

        var area = _accountRepository.GetServiceArea(providerId);
        var radiusKm = area?.radiusKm ?? area?.distance ?? 10d;
        if (!double.IsFinite(radiusKm) || radiusKm <= 0 || radiusKm > 1000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var eligible = _serviceRepository.GetPromotionRecipients(providerId, radiusKm, request.RecipientCount);
        if (eligible.Count < request.RecipientCount)
            return Conflict(new
            {
                status = "quote_conflict",
                campaignId = (string)null,
                recipientCount = eligible.Count,
                message = "The eligible audience changed. Refresh the promotion quote before checkout."
            });

        var price = await _paymentRepository.GetPromotionPriceInfoAsync(profile.Country, ct);
        if (price == null || price.AmountMinor <= 0 || string.IsNullOrWhiteSpace(price.CurrencyCode))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "payment_unavailable",
                paymentAvailable = false,
                message = "No active Service Promotion price is configured for this country."
            });

        var currency = price.CurrencyCode.ToUpperInvariant();
        var totalMinor = checked(price.AmountMinor * request.RecipientCount);
        var minimumTotal = price.AmountMinor * 10L;
        var configuredMinimum = _configuration[$"Promotion:MinimumTotalAmountMinor:{currency}"];
        if (long.TryParse(configuredMinimum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var configuredMinor) && configuredMinor > minimumTotal)
            minimumTotal = configuredMinor;
        if (currency is "EUR" or "USD" or "CAD" or "GBP")
            minimumTotal = Math.Max(minimumTotal, 250L);
        else if (currency == "PLN")
            minimumTotal = Math.Max(minimumTotal, 1000L);
        else if (currency == "MXN")
            minimumTotal = Math.Max(minimumTotal, 5000L);

        var minRecipients = (int)Math.Max(10L, (minimumTotal + price.AmountMinor - 1L) / price.AmountMinor);
        if (request.RecipientCount < minRecipients ||
            totalMinor != request.ExpectedTotalAmountMinor ||
            !string.Equals(currency, request.ExpectedCurrency, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(request.ExpectedPriceId) &&
             !string.Equals(price.PriceId, request.ExpectedPriceId, StringComparison.Ordinal)))
        {
            return Conflict(new
            {
                status = "quote_conflict",
                recipientCount = eligible.Count,
                unitAmountMinor = price.AmountMinor,
                totalAmountMinor = totalMinor,
                minimumTotalAmountMinor = minimumTotal,
                minRecipients,
                currency = currency.ToLowerInvariant(),
                priceId = price.PriceId,
                message = "The promotion price or minimum audience changed. Refresh the quote before checkout."
            });
        }

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway,
                new { status = "error", message = "Could not create a Stripe customer for this account." });

        var campaignId = campaignGuid.ToString();
        var validUntil = DateTime.UtcNow.AddDays(5);
        try
        {
            var intent = await _paymentRepository.CreatePromotionPaymentIntentAsync(
                customerId, providerId, campaignId, request.ServiceId, request.RecipientCount,
                radiusKm, totalMinor, currency, price.PriceId, validUntil, campaignId, null, ct);
            var ephemeralKey = await _paymentRepository.CreateEphemeralKeyAsync(customerId, ct);
            return Ok(new
            {
                campaignId,
                id = campaignId,
                status = intent.Status,
                paymentRequired = true,
                clientSecret = intent.ClientSecret,
                paymentIntentClientSecret = intent.ClientSecret,
                publishableKey = _configuration["AppSettings:StripePublishableKey"] ?? _configuration["Stripe:PublishableKey"],
                currency = currency,
                totalAmountMinor = totalMinor,
                amountMinor = totalMinor,
                customer = new { id = customerId, ephemeralKeySecret = ephemeralKey },
                customerId,
                ephemeralKeySecret = ephemeralKey,
                validUntil
            });
        }
        catch (StripeException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { status = "error", message = ex.Message });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-campaign/{campaignId}/verify")]
    public async Task<IActionResult> VerifyPromotionCampaign([FromRoute] string campaignId, CancellationToken ct)
    {
        if (!Guid.TryParse(campaignId, out var campaignGuid) || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = "Stripe customer is not available." });

        try
        {
            var intents = await _paymentRepository.ListPromotionPaymentIntentsAsync(customerId, campaignGuid.ToString(), ct);
            if (intents.Count == 0)
                return NotFound(new { status = "not_found", paid = false, campaignId });

            foreach (var intent in intents)
            {
                if (!intent.Metadata.TryGetValue("provider_id", out var owner) || owner != providerId.ToString())
                    return NotFound(new { status = "not_found", paid = false, campaignId });
            }

            var paidIntent = intents.FirstOrDefault(x => string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase));
            if (paidIntent == null)
                return Conflict(new { status = "payment_pending", paid = false, campaignId, message = "The promotion payment has not completed yet." });

            var refundStatus = paidIntent.Metadata.GetValueOrDefault("promotion_refund_status");
            if (string.Equals(refundStatus, "refunded", StringComparison.OrdinalIgnoreCase))
                return Ok(new { status = "refunded", paid = false, refunded = true, campaignId });

            var dispatchStatus = paidIntent.Metadata.TryGetValue("promotion_dispatch_status", out var storedStatus)
                ? storedStatus : "pending";
            if (string.Equals(dispatchStatus, "sent", StringComparison.OrdinalIgnoreCase))
                return Ok(new { status = "paid", paid = true, campaignId, notificationsSent = paidIntent.Metadata.TryGetValue("promotion_notifications_sent", out var sentText) && int.TryParse(sentText, out var sentCount) ? sentCount : 0 });
            if (string.Equals(dispatchStatus, "refunded", StringComparison.OrdinalIgnoreCase))
                return Conflict(new { status = "refunded", paid = false, refunded = true, campaignId, message = "The promotion payment was refunded because notification delivery failed." });
            if (string.Equals(dispatchStatus, "sending", StringComparison.OrdinalIgnoreCase) &&
                DateTime.TryParse(paidIntent.Metadata.GetValueOrDefault("promotion_dispatch_started_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dispatchStartedAt) &&
                DateTime.UtcNow - dispatchStartedAt < TimeSpan.FromMinutes(5))
            {
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    var refreshed = await _paymentRepository.ListPromotionPaymentIntentsAsync(customerId, campaignGuid.ToString(), ct);
                    paidIntent = refreshed.FirstOrDefault(x => string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase));
                    if (paidIntent == null) break;
                    dispatchStatus = paidIntent.Metadata.GetValueOrDefault("promotion_dispatch_status") ?? "pending";
                    if (string.Equals(dispatchStatus, "sent", StringComparison.OrdinalIgnoreCase))
                        return Ok(new { status = "paid", paid = true, campaignId, notificationsSent = paidIntent.Metadata.TryGetValue("promotion_notifications_sent", out var refreshedSentText) && int.TryParse(refreshedSentText, out var refreshedSentCount) ? refreshedSentCount : 0 });
                    if (string.Equals(dispatchStatus, "failed", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dispatchStatus, "refunded", StringComparison.OrdinalIgnoreCase))
                        break;
                }
                if (string.Equals(dispatchStatus, "sending", StringComparison.OrdinalIgnoreCase))
                    return Conflict(new { status = "dispatching", paid = true, campaignId, message = "Promotion notifications are still being delivered. Retry verification shortly." });
            }

            var metadata = paidIntent.Metadata.ToDictionary(x => x.Key, x => x.Value);
            metadata["promotion_dispatch_status"] = "sending";
            metadata["promotion_dispatch_started_at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            await _paymentRepository.UpdatePaymentIntentMetadataAsync(paidIntent.Id, metadata, ct);

            var sent = 0;
            try
            {
                if (!Guid.TryParse(metadata.GetValueOrDefault("service_id"), out var serviceId) ||
                    !int.TryParse(metadata.GetValueOrDefault("recipient_count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var recipientCount) ||
                    !double.TryParse(metadata.GetValueOrDefault("radius_km"), NumberStyles.Float, CultureInfo.InvariantCulture, out var radiusKm))
                    throw new InvalidOperationException("Promotion campaign metadata is incomplete.");

                var validUntil = DateTime.TryParse(metadata.GetValueOrDefault("valid_until"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedExpiry)
                    ? parsedExpiry : DateTime.UtcNow.AddDays(5);
                if (validUntil <= DateTime.UtcNow)
                    throw new InvalidOperationException("This promotion campaign has expired.");

                var recipients = _serviceRepository.GetPromotionRecipients(providerId, radiusKm, recipientCount);
                if (recipients.Count == 0)
                    throw new InvalidOperationException("No eligible recipients are available for this promotion.");

                var description = metadata.GetValueOrDefault("description") ?? string.Empty;
                sent = await _notificationsRepository.SendServicePromotionPushAsync(
                    providerId, serviceId, recipients.Select(x => x.id), description,
                    validUntil, campaignGuid, Culture, ct);
                if (sent <= 0)
                    throw new InvalidOperationException("No active recipient devices accepted the promotion notification.");

                metadata["promotion_dispatch_status"] = "sent";
                metadata["promotion_notifications_sent"] = sent.ToString(CultureInfo.InvariantCulture);
                metadata["promotion_dispatched_at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                await _paymentRepository.UpdatePaymentIntentMetadataAsync(paidIntent.Id, metadata, ct);

                foreach (var other in intents.Where(x => x.Id != paidIntent.Id &&
                    !string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(x.Status, "canceled", StringComparison.OrdinalIgnoreCase)))
                {
                    try { await _paymentRepository.CancelPaymentIntentAsync(other.Id, ct); }
                    catch (StripeException) { }
                }

                return Ok(new { status = "paid", paid = true, campaignId, recipients = recipients.Count, notificationsSent = sent });
            }
            catch (Exception ex)
            {
                metadata["promotion_dispatch_status"] = "failed";
                metadata["promotion_dispatch_error"] = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message;
                if (sent == 0)
                {
                    try
                    {
                        var refund = await _paymentRepository.RefundPaymentIntentAsync(paidIntent.Id, ct);
                        metadata["promotion_refund_status"] = "refunded";
                        metadata["promotion_refund_id"] = refund.Id;
                        metadata["promotion_dispatch_status"] = "refunded";
                    }
                    catch (Exception refundError)
                    {
                        metadata["promotion_refund_status"] = "failed";
                        metadata["promotion_refund_error"] = refundError.Message.Length > 400
                            ? refundError.Message[..400] : refundError.Message;
                    }
                }
                await _paymentRepository.UpdatePaymentIntentMetadataAsync(paidIntent.Id, metadata, ct);
                var refunded = string.Equals(metadata.GetValueOrDefault("promotion_refund_status"), "refunded", StringComparison.OrdinalIgnoreCase);
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { status = refunded ? "refunded" : "dispatch_failed", paid = !refunded, refunded, campaignId, message = ex.Message });
            }
        }
        catch (StripeException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = ex.Message });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-campaign/{campaignId}/cancel")]
    public async Task<IActionResult> CancelPromotionCampaign([FromRoute] string campaignId, CancellationToken ct)
    {
        if (!Guid.TryParse(campaignId, out var campaignGuid) || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = "Stripe customer is not available." });

        try
        {
            var intents = await _paymentRepository.ListPromotionPaymentIntentsAsync(customerId, campaignGuid.ToString(), ct);
            if (intents.Count == 0)
                return NotFound(new { status = "not_found", campaignId });

            if (intents.Any(x => x.Metadata.TryGetValue("provider_id", out var owner) && owner != providerId.ToString()))
                return NotFound(new { status = "not_found", campaignId });
            if (intents.Any(x => string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase)))
                return Conflict(new { status = "paid", paid = true, campaignId, message = "A paid promotion cannot be cancelled; verify it to dispatch the notifications." });

            foreach (var intent in intents.Where(x => !string.Equals(x.Status, "canceled", StringComparison.OrdinalIgnoreCase)))
            {
                try { await _paymentRepository.CancelPaymentIntentAsync(intent.Id, ct); }
                catch (StripeException ex)
                {
                    return StatusCode(StatusCodes.Status502BadGateway, new { status = "cancel_failed", campaignId, message = ex.Message });
                }
            }

            return Ok(new { status = "canceled", paid = false, campaignId });
        }
        catch (StripeException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = ex.Message });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/PixPayment/PromotionPix")]
    public async Task<IActionResult> CreatePromotionPix([FromBody] PromotionPixRequest request, CancellationToken ct)
    {
        if (request == null || !Guid.TryParse(request.CampaignId, out var campaignGuid) ||
            string.IsNullOrWhiteSpace(request.PayerName) ||
            string.IsNullOrWhiteSpace(request.PayerEmail) || !request.PayerEmail.Contains('@'))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var taxId = Regex.Replace(request.TaxId ?? string.Empty, @"[^0-9]", string.Empty);
        if (!IsValidBrazilianTaxId(taxId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (!TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        if (!_notificationsRepository.IsServicePromotionPushConfigured())
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "delivery_unavailable",
                paymentAvailable = false,
                message = "Promotion notifications are not configured. No payment has been created."
            });

        var profile = _accountRepository.GetUserData(providerId, Culture);
        if (profile == null)
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = "Stripe customer is not available." });

        try
        {
            var intents = await _paymentRepository.ListPromotionPaymentIntentsAsync(customerId, campaignGuid.ToString(), ct);
            if (intents.Count == 0)
                return NotFound(new { status = "not_found", campaignId = campaignGuid.ToString() });

            if (intents.Any(x => !x.Metadata.TryGetValue("provider_id", out var owner) || owner != providerId.ToString()))
                return NotFound(new { status = "not_found", campaignId = campaignGuid.ToString() });

            var succeeded = intents.FirstOrDefault(x => string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase));
            if (succeeded != null)
                return Ok(new { status = "paid", campaignId = campaignGuid.ToString(), currency = succeeded.Currency, totalAmountMinor = succeeded.Amount });

            var pixIntent = intents.FirstOrDefault(x =>
                x.Metadata.TryGetValue("method", out var methodName) && methodName == "pix" &&
                !string.Equals(x.Status, "canceled", StringComparison.OrdinalIgnoreCase));
            if (pixIntent == null)
            {
                var source = intents.FirstOrDefault(x => x.Metadata.TryGetValue("method", out var methodName) && methodName == "card")
                    ?? intents.FirstOrDefault();
                if (source == null)
                    return NotFound(new { status = "not_found", campaignId = campaignGuid.ToString() });
                if (!string.Equals(source.Currency, "brl", StringComparison.OrdinalIgnoreCase))
                    return StatusCode(StatusCodes.Status400BadRequest,
                        new { status = "unsupported_currency", message = "Promotion PIX is only available for BRL campaigns." });

                if (!Guid.TryParse(source.Metadata.GetValueOrDefault("service_id"), out var serviceId) ||
                    !int.TryParse(source.Metadata.GetValueOrDefault("recipient_count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var recipientCount) ||
                    !double.TryParse(source.Metadata.GetValueOrDefault("radius_km"), NumberStyles.Float, CultureInfo.InvariantCulture, out var radiusKm) ||
                    !DateTime.TryParse(source.Metadata.GetValueOrDefault("valid_until"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var validUntil))
                    return StatusCode(StatusCodes.Status409Conflict, new { status = "campaign_invalid", campaignId = campaignGuid.ToString() });

                if (validUntil <= DateTime.UtcNow)
                    return StatusCode(StatusCodes.Status409Conflict, new { status = "campaign_expired", campaignId = campaignGuid.ToString() });

                pixIntent = await _paymentRepository.CreatePromotionPixPaymentIntentAsync(
                    customerId, providerId, campaignGuid.ToString(), serviceId, recipientCount,
                    radiusKm, source.Amount, source.Currency, source.Metadata.GetValueOrDefault("price_id"),
                    validUntil, request.PayerName.Trim(), request.PayerEmail.Trim(), taxId,
                    campaignGuid.ToString() + ":pix", source.Metadata.GetValueOrDefault("description"), ct);
            }

            var display = pixIntent.RawJObject?["next_action"]?["pix_display_qr_code"] as JObject;
            var pixCode = display?["data"]?.Value<string>();
            var qrImageUrl = display?["image_url_png"]?.Value<string>();
            var expiresAt = display?["expires_at"]?.Value<long?>();
            if (string.IsNullOrWhiteSpace(pixCode))
            {
                if (string.Equals(pixIntent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
                    return Ok(new { status = "paid", campaignId = campaignGuid.ToString(), currency = pixIntent.Currency, totalAmountMinor = pixIntent.Amount });
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { status = "pix_unavailable", campaignId = campaignGuid.ToString(), message = "Stripe did not return a PIX QR code." });
            }

            return Ok(new
            {
                status = pixIntent.Status,
                campaignId = campaignGuid.ToString(),
                pixCode,
                qrImageUrl,
                expiresAt,
                currency = pixIntent.Currency,
                totalAmountMinor = pixIntent.Amount,
                amountMinor = pixIntent.Amount
            });
        }
        catch (StripeException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = ex.Message });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/create-promotion-payment-intent")]
    public async Task<IActionResult> CreatePromotionPaymentIntent([FromBody] SendServicePromotionRequest request, CancellationToken ct)
    {
        if (request?.ServiceTypeId == null || request.ServiceTypeId == Guid.Empty ||
            (request.MaxRecipients.HasValue && (request.MaxRecipients.Value < 10 || request.MaxRecipients.Value > 1000)))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (!TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        if (!_serviceRepository.ProviderOffersService(providerId, request.ServiceTypeId.Value))
            return ErrorResponse(CommonConsts.E113, HttpStatusCode.BadRequest);
        if (!_notificationsRepository.IsServicePromotionPushConfigured())
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "delivery_unavailable",
                paymentAvailable = false,
                message = "Promotion notifications are not configured. No payment has been created."
            });

        var profile = _accountRepository.GetUserData(providerId, Culture);
        if (profile == null || string.IsNullOrWhiteSpace(profile.Country))
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);

        var area = _accountRepository.GetServiceArea(providerId);
        var radiusKm = request.RadiusKm > 0 ? request.RadiusKm : area?.radiusKm ?? area?.distance ?? 10d;
        if (!double.IsFinite(radiusKm) || radiusKm <= 0 || radiusKm > 1000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var eligible = _serviceRepository.GetPromotionRecipients(providerId, radiusKm, request.MaxRecipients ?? 1000);
        var recipientCount = request.MaxRecipients ?? eligible.Count;
        if (recipientCount < 10 || eligible.Count < recipientCount)
            return Conflict(new
            {
                status = "audience_too_small",
                recipientCount = eligible.Count,
                minRecipients = 10,
                message = "At least 10 eligible recipients are required for a promotion."
            });

        var price = await _paymentRepository.GetPromotionPriceInfoAsync(profile.Country, ct);
        if (price == null || price.AmountMinor <= 0 || string.IsNullOrWhiteSpace(price.CurrencyCode))
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { status = "payment_unavailable", paymentAvailable = false, message = "No active Service Promotion price is configured for this country." });

        var currency = price.CurrencyCode.ToUpperInvariant();
        var totalMinor = checked(price.AmountMinor * recipientCount);
        var minimumTotal = price.AmountMinor * 10L;
        var configuredMinimum = _configuration[$"Promotion:MinimumTotalAmountMinor:{currency}"];
        if (long.TryParse(configuredMinimum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var configuredMinor) && configuredMinor > minimumTotal)
            minimumTotal = configuredMinor;
        if (currency is "EUR" or "USD" or "CAD" or "GBP")
            minimumTotal = Math.Max(minimumTotal, 250L);
        else if (currency == "PLN")
            minimumTotal = Math.Max(minimumTotal, 1000L);
        else if (currency == "MXN")
            minimumTotal = Math.Max(minimumTotal, 5000L);

        var minRecipients = (int)Math.Max(10L, (minimumTotal + price.AmountMinor - 1L) / price.AmountMinor);
        if (recipientCount < minRecipients)
            return Conflict(new { status = "quote_conflict", minRecipients, minimumTotalAmountMinor = minimumTotal });

        var customerId = await EnsureStripeCustomerAsync(providerId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = "Stripe customer is not available." });

        var campaignId = Guid.NewGuid().ToString();
        var validUntil = DateTime.UtcNow.AddDays(5);
        try
        {
            var intent = await _paymentRepository.CreatePromotionPaymentIntentAsync(
                customerId, providerId, campaignId, request.ServiceTypeId.Value, recipientCount,
                radiusKm, totalMinor, currency, price.PriceId, validUntil, campaignId, request.Message, ct);
            var ephemeralKey = await _paymentRepository.CreateEphemeralKeyAsync(customerId, ct);
            return Ok(new
            {
                campaignId,
                id = campaignId,
                paymentIntentId = intent.Id,
                clientSecret = intent.ClientSecret,
                paymentIntentClientSecret = intent.ClientSecret,
                publishableKey = _configuration["AppSettings:StripePublishableKey"] ?? _configuration["Stripe:PublishableKey"],
                status = intent.Status,
                paymentRequired = true,
                currency,
                totalAmountMinor = totalMinor,
                amountMinor = totalMinor,
                customer = new { id = customerId, ephemeralKeySecret = ephemeralKey },
                customerId,
                ephemeralKeySecret = ephemeralKey,
                validUntil
            });
        }
        catch (StripeException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "error", message = ex.Message });
        }
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Payment/webhook")]
    public async Task<IActionResult> StripeWebhook(CancellationToken ct)
    {
        var webhookSecret = _configuration["AppSettings:StripeWebhookSecret"] ?? _configuration["Stripe:WebhookSecret"] ?? _configuration["StripeWebhookSecret"];
        if (string.IsNullOrWhiteSpace(webhookSecret) || webhookSecret.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Stripe webhook secret is not configured." });

        var signature = Request.Headers["Stripe-Signature"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(signature))
            return BadRequest(new { message = "Stripe-Signature header is required." });

        string json;
        using (var reader = new StreamReader(Request.Body))
            json = await reader.ReadToEndAsync(ct);

        Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(json, signature, webhookSecret);
        }
        catch (StripeException)
        {
            return BadRequest(new { message = "Stripe webhook signature validation failed." });
        }

        if (!string.Equals(stripeEvent.Type, "payment_intent.succeeded", StringComparison.OrdinalIgnoreCase))
            return Ok(new { received = true });

        if (stripeEvent.Data.Object is not PaymentIntent intent ||
            intent.Metadata == null ||
            !intent.Metadata.TryGetValue("purpose", out var purpose) ||
            purpose != "service_promotion")
            return Ok(new { received = true });

        if (!Guid.TryParse(intent.Metadata.GetValueOrDefault("provider_id"), out var providerId) ||
            !Guid.TryParse(intent.Metadata.GetValueOrDefault("campaign_id"), out var campaignId))
            return BadRequest(new { message = "Promotion payment metadata is incomplete." });

        var dispatched = await DispatchPromotionAsync(intent, providerId, campaignId, ct);
        return dispatched
            ? Ok(new { received = true, status = "promotion_dispatched", campaignId })
            : StatusCode(StatusCodes.Status500InternalServerError, new { received = false, status = "promotion_dispatch_failed", campaignId });
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/create-setup-intent")]
    public async Task<IActionResult> CreateSetupIntent(CancellationToken ct)
    {
        if (!TryGetProviderContact(out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        var customerId = await EnsureStripeCustomerAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "Could not create a Stripe customer for this account." });

        var setupIntent = await _paymentRepository.CreateSetupIntentAsync(customerId, ct);
        var ephemeralKey = await _paymentRepository.CreateEphemeralKeyAsync(customerId, ct);
        return Ok(new
        {
            setupIntentId = setupIntent.Id,
            clientSecret = setupIntent.ClientSecret,
            setupIntentClientSecret = setupIntent.ClientSecret,
            customerId,
            ephemeralKey,
            ephemeralKeySecret = ephemeralKey,
            publishableKey = _configuration["AppSettings:StripePublishableKey"] ?? _configuration["Stripe:PublishableKey"]
        });
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Account/CreditCard")]
    public IActionResult AddLegacyCreditCard()
    {
        // The legacy screen posts raw PAN/CVV to the API. Do not accept or
        // persist raw card data; new cards must be tokenized by Stripe SDK.
        return StatusCode(StatusCodes.Status501NotImplemented,
            new { message = "Raw card details are not accepted. Add a card through the secure Stripe payment flow." });
    }

    [HttpDelete]
    [ApiAuthorize]
    [Route("/api/Account/CreditCard")]
    public async Task<IActionResult> DeleteLegacyCreditCard(CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out _))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        if (string.IsNullOrWhiteSpace(details.StripeCustomerId))
            return NoContent();

        await _paymentRepository.DeleteFirstPaymentMethodAsync(details.StripeCustomerId, ct);
        return NoContent();
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/list-payment-methods")]
    public async Task<IActionResult> GetListPaymentMethods(CancellationToken ct)
    {
        if (!TryGetProviderContact(out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        var customerId = await EnsureStripeCustomerAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return Ok(new { data = Array.Empty<object>() });

        var result = await _paymentRepository.ListPaymentMethodsAsync(customerId, ct);
        return Ok(new { data = result });
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/info-credit-card")]
    public async Task<IActionResult> GetPriceInfo(CancellationToken ct)
    {
        if (!TryGetProviderContact(out var contactId))
            return ErrorResponse(CommonConsts.E515, HttpStatusCode.Unauthorized);

        var profile = _accountRepository.GetUserData(contactId, Culture);
        if (profile == null || string.IsNullOrWhiteSpace(profile.Country))
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);

        var customerId = await EnsureStripeCustomerAsync(contactId, ct);
        var result = await _paymentRepository.GetPriceInfoAsync(profile.Country, customerId, ct);
        return result == null
            ? ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest)
            : Ok(result);
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/AcceptanceCheckout")]
    public async Task<IActionResult> AcceptanceCheckout([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var orderId = request == null ? Guid.Empty : (request.Id != Guid.Empty ? request.Id : request.OrderId);
        if (orderId == Guid.Empty || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E168, HttpStatusCode.BadRequest);

        try
        {
            var state = _providerRepository.GetAcceptanceState(providerId, orderId);
            if (state.AlreadyAccepted)
                return Ok(AcceptedResponse(orderId));
            var stateError = AcceptanceStateError(state, orderId);
            if (stateError != null)
                return stateError;

            if (!state.PaymentRequired)
                return AcceptAfterVerifiedPayment(providerId, orderId);

            var customerId = await EnsureStripeCustomerAsync(providerId, ct);
            if (string.IsNullOrWhiteSpace(customerId))
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { status = "error", message = "Could not create a Stripe customer for this account." });

            var intent = await _paymentRepository.CreateAcceptancePaymentIntentAsync(
                customerId, providerId, orderId, state.CountryName, ct);
            string ephemeralKey = string.Empty;
            try { ephemeralKey = await _paymentRepository.CreateEphemeralKeyAsync(customerId, ct); }
            catch (StripeException) { }

            return Ok(new
            {
                paymentRequired = true,
                status = "pending_payment",
                accepted = false,
                paid = false,
                orderId,
                acceptanceId = intent.Id,
                paymentIntentId = intent.Id,
                clientSecret = intent.ClientSecret,
                publishableKey = _configuration["AppSettings:StripePublishableKey"] ?? _configuration["Stripe:PublishableKey"],
                currency = (intent.Currency ?? string.Empty).ToUpperInvariant(),
                totalAmountMinor = intent.Amount,
                amountCents = intent.Amount,
                amount = intent.Amount,
                customerId,
                ephemeralKey,
                ephemeralKeySecret = ephemeralKey,
                customer = new { id = customerId, ephemeralKeySecret = ephemeralKey }
            });
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { status = "error", message = AcceptanceExceptionMessage(ex) });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/VerifyAcceptance")]
    public async Task<IActionResult> VerifyAcceptance([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var orderId = request == null ? Guid.Empty : (request.Id != Guid.Empty ? request.Id : request.OrderId);
        if (orderId == Guid.Empty || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E168, HttpStatusCode.BadRequest);

        try
        {
            var state = _providerRepository.GetAcceptanceState(providerId, orderId);
            if (state.AlreadyAccepted)
                return Ok(AcceptedResponse(orderId));
            var stateError = AcceptanceStateError(state, orderId);
            if (stateError != null)
                return stateError;
            if (!state.PaymentRequired)
                return AcceptAfterVerifiedPayment(providerId, orderId);

            var customerId = await EnsureStripeCustomerAsync(providerId, ct);
            var acceptanceId = request.AcceptanceId ?? request.SessionId;
            var verify = await _paymentRepository.VerifyAcceptancePaymentAsync(
                acceptanceId, customerId, providerId, orderId, state.CountryName, ct);

            if (verify?.Outcome == "paid")
                return AcceptAfterVerifiedPayment(providerId, orderId);
            if (verify?.Outcome == "pending")
                return StatusCode(402, new
                {
                    paymentRequired = true,
                    status = "pending",
                    accepted = false,
                    paid = false,
                    orderId,
                    message = verify.Message ?? "Payment not completed yet."
                });

            return BadRequest(new
            {
                status = "invalid",
                accepted = false,
                paid = false,
                orderId,
                message = verify?.Message ?? "The acceptance payment could not be verified."
            });
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { status = "error", message = AcceptanceExceptionMessage(ex) });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Provider/CancelAcceptance")]
    public async Task<IActionResult> CancelAcceptance([FromBody] AcceptanceVerifyRequest request, CancellationToken ct)
    {
        var orderId = request == null ? Guid.Empty : (request.Id != Guid.Empty ? request.Id : request.OrderId);
        if (orderId == Guid.Empty || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E168, HttpStatusCode.BadRequest);

        try
        {
            var state = _providerRepository.GetAcceptanceState(providerId, orderId);
            if (state.AlreadyAccepted)
                return Ok(AcceptedResponse(orderId));
            var stateError = AcceptanceStateError(state, orderId);
            if (stateError != null)
                return stateError;

            var details = _userDetailsRepository.GetByUserId(UserId);
            var customerId = details?.StripeCustomerId;
            var acceptanceId = request.AcceptanceId ?? request.SessionId;
            var cancel = await _paymentRepository.CancelAcceptancePaymentAsync(
                acceptanceId, customerId, providerId, orderId, ct);
            if (cancel == null || !cancel.Success)
            {
                var status = string.Equals(cancel?.Status, "not_found", StringComparison.OrdinalIgnoreCase)
                    ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest;
                return StatusCode((int)status, new
                {
                    status = cancel?.Status ?? "error",
                    accepted = false,
                    paid = false,
                    orderId,
                    message = cancel?.Message ?? "The acceptance payment could not be cancelled."
                });
            }

            return Ok(new
            {
                status = cancel.Status,
                accepted = false,
                paid = string.Equals(cancel.Status, "succeeded", StringComparison.OrdinalIgnoreCase),
                orderId
            });
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { status = "error", message = AcceptanceExceptionMessage(ex) });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/PixPayment/AcceptancePix")]
    public async Task<IActionResult> AcceptancePix([FromBody] AcceptancePixRequest request, CancellationToken ct)
    {
        var orderId = request == null ? Guid.Empty : (request.Id != Guid.Empty ? request.Id : request.OrderId);
        if (orderId == Guid.Empty || !TryGetProviderContact(out var providerId))
            return ErrorResponse(CommonConsts.E168, HttpStatusCode.BadRequest);

        var taxId = new string((request.TaxId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (string.IsNullOrWhiteSpace(request.PayerName) ||
            string.IsNullOrWhiteSpace(request.PayerEmail) ||
            !request.PayerEmail.Contains("@") ||
            (taxId.Length != 11 && taxId.Length != 14))
            return BadRequest(new
            {
                status = "invalid",
                message = "Payer name, a valid payer email and a CPF (11 digits) or CNPJ (14 digits) tax id are required."
            });

        try
        {
            var state = _providerRepository.GetAcceptanceState(providerId, orderId);
            if (state.AlreadyAccepted)
                return Ok(new { status = "paid", accepted = true, paid = true, pixCode = string.Empty, orderId });
            var stateError = AcceptanceStateError(state, orderId);
            if (stateError != null)
                return stateError;
            if (!state.PaymentRequired)
                return AcceptAfterVerifiedPayment(providerId, orderId, true);

            var customerId = await EnsureStripeCustomerAsync(providerId, ct);
            if (string.IsNullOrWhiteSpace(customerId))
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { status = "error", message = "Could not create a Stripe customer for this account." });

            var pix = await _paymentRepository.CreateAcceptancePixPaymentIntentAsync(
                customerId, providerId, orderId, state.CountryName,
                request.PayerName.Trim(), request.PayerEmail.Trim(), taxId, ct);
            var status = string.Equals(pix.PaymentIntent?.Status, "succeeded", StringComparison.OrdinalIgnoreCase)
                ? "paid" : pix.PaymentIntent?.Status ?? "pending";
            return Ok(new
            {
                status,
                accepted = false,
                paid = status == "paid",
                orderId,
                acceptanceId = pix.PaymentIntent?.Id,
                paymentIntentId = pix.PaymentIntent?.Id,
                originalAcceptanceId = request.AcceptanceId,
                pixCode = pix.PixCode ?? string.Empty,
                qrImageUrl = pix.QrImageUrl,
                expiresAt = pix.ExpiresAt,
                currency = pix.Currency,
                totalAmountMinor = pix.AmountMinor,
                amountCents = pix.AmountMinor
            });
        }
        catch (Exception ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { status = "error", message = AcceptanceExceptionMessage(ex) });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-quote")]
    public async Task<IActionResult> GetPromotionQuote([FromBody] PromotionQuoteRequest request, CancellationToken ct)
    {
        if (request == null || request.RecipientCount < 10 || request.RecipientCount > 1000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);
        if (!TryGetProviderContact(out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        if (!_notificationsRepository.IsServicePromotionPushConfigured())
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "delivery_unavailable",
                paymentAvailable = false,
                message = "Promotion notifications are not configured."
            });

        var profile = _accountRepository.GetUserData(contactId, Culture);
        if (profile == null || string.IsNullOrWhiteSpace(profile.Country))
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);

        var area = _accountRepository.GetServiceArea(contactId);
        var radiusKm = area?.radiusKm ?? area?.distance ?? 10d;
        if (!double.IsFinite(radiusKm) || radiusKm <= 0 || radiusKm > 1000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var availableRecipients = _serviceRepository.GetPromotionRecipients(contactId, radiusKm).Count;
        if (request.RecipientCount > availableRecipients)
            return Conflict(new
            {
                status = "quote_conflict",
                recipientCount = availableRecipients,
                message = "The selected audience is larger than the current eligible audience."
            });

        var price = await _paymentRepository.GetPromotionPriceInfoAsync(profile.Country, ct);
        if (price == null || price.AmountMinor <= 0 || string.IsNullOrWhiteSpace(price.CurrencyCode))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "payment_unavailable",
                paymentAvailable = false,
                message = "No active Service Promotion price is configured for this country."
            });

        var currency = price.CurrencyCode.ToUpperInvariant();
        var minimumTotal = price.AmountMinor * 10L;
        var configuredMinimum = _configuration[$"Promotion:MinimumTotalAmountMinor:{currency}"];
        if (long.TryParse(configuredMinimum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var configuredMinor) && configuredMinor > minimumTotal)
            minimumTotal = configuredMinor;
        if (currency is "EUR" or "USD" or "CAD" or "GBP")
            minimumTotal = Math.Max(minimumTotal, 250L);
        else if (currency == "PLN")
            minimumTotal = Math.Max(minimumTotal, 1000L);
        else if (currency == "MXN")
            minimumTotal = Math.Max(minimumTotal, 5000L);

        var minRecipients = (int)Math.Max(10L, (minimumTotal + price.AmountMinor - 1L) / price.AmountMinor);
        var decimals = currency is "BIF" or "CLP" or "DJF" or "GNF" or "HUF" or "JPY" or "KMF" or "KRW" or
            "MGA" or "PYG" or "RWF" or "UGX" or "VND" or "VUV" or "XAF" or "XOF" or "XPF" ? 0 : 2;
        return Ok(new
        {
            recipientCount = request.RecipientCount,
            unitAmountMinor = price.AmountMinor,
            pricePerRecipientMinor = price.AmountMinor,
            totalAmountMinor = checked(price.AmountMinor * request.RecipientCount),
            minimumTotalAmountMinor = minimumTotal,
            minTotalAmountMinor = minimumTotal,
            minRecipients,
            minimumRecipients = minRecipients,
            currency = currency.ToLowerInvariant(),
            currencyDecimals = decimals,
            priceId = price.PriceId,
            productId = price.ProductId,
            paymentRequired = true,
            paymentAvailable = false,
            reason = "promotion_campaign_delivery_not_configured"
        });
    }

    [HttpGet]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-policy")]
    public async Task<IActionResult> GetPromotionPolicy(CancellationToken ct)
    {
        if (!TryGetProviderContact(out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);
        if (!_notificationsRepository.IsServicePromotionPushConfigured())
        {
            return Ok(new
            {
                enabled = false,
                minRecipients = 10,
                minimumTotalAmountMinor = 0,
                unitAmountMinor = 0,
                paymentRequired = true,
                paymentAvailable = false,
                currency = (string)null,
                currencyDecimals = 2
            });
        }

        var profile = _accountRepository.GetUserData(contactId, Culture);
        var price = string.IsNullOrWhiteSpace(profile?.Country)
            ? null
            : await _paymentRepository.GetPromotionPriceInfoAsync(profile.Country, ct);
        if (price == null || price.AmountMinor <= 0 || string.IsNullOrWhiteSpace(price.CurrencyCode))
        {
            return Ok(new
            {
                enabled = false,
                minRecipients = 10,
                minimumTotalAmountMinor = 0,
                unitAmountMinor = 0,
                paymentRequired = true,
                paymentAvailable = false,
                currency = (string)null,
                currencyDecimals = 2
            });
        }

        var currency = price.CurrencyCode.ToUpperInvariant();
        var minimumTotal = price.AmountMinor * 10L;
        var configuredMinimum = _configuration[$"Promotion:MinimumTotalAmountMinor:{currency}"];
        if (long.TryParse(configuredMinimum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var configuredMinor) && configuredMinor > minimumTotal)
            minimumTotal = configuredMinor;
        if (currency is "EUR" or "USD" or "CAD" or "GBP")
            minimumTotal = Math.Max(minimumTotal, 250L);
        else if (currency == "PLN")
            minimumTotal = Math.Max(minimumTotal, 1000L);
        else if (currency == "MXN")
            minimumTotal = Math.Max(minimumTotal, 5000L);

        var decimals = currency is "BIF" or "CLP" or "DJF" or "GNF" or "HUF" or "JPY" or "KMF" or "KRW" or
            "MGA" or "PYG" or "RWF" or "UGX" or "VND" or "VUV" or "XAF" or "XOF" or "XPF" ? 0 : 2;
        return Ok(new
        {
            enabled = true,
            minRecipients = 10,
            minimumTotalAmountMinor = minimumTotal,
            unitAmountMinor = price.AmountMinor,
            paymentRequired = true,
            paymentAvailable = false,
            reason = "promotion_campaign_delivery_not_configured",
            currency = currency.ToLowerInvariant(),
            currencyDecimals = decimals
        });
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/promotion-audience")]
    public IActionResult GetPromotionAudience([FromQuery] double? radius = null, [FromQuery] double? latitude = null, [FromQuery] double? longitude = null)
    {
        // The mobile wizard requests this endpoint without a radius. In that case
        // use the provider's saved CRM service area, not an arbitrary 10 km default.
        // Coordinates are also taken from the authenticated CRM profile; caller
        // supplied coordinates are intentionally ignored.
        _ = latitude;
        _ = longitude;

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return ErrorResponse(CommonConsts.E501, HttpStatusCode.Unauthorized);

        if (radius.HasValue && (!double.IsFinite(radius.Value) || radius.Value <= 0 || radius.Value > 1000))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var serviceArea = _accountRepository.GetServiceArea(contactId);
        var resolvedRadius = radius ?? serviceArea?.radiusKm ?? serviceArea?.distance ?? 10d;
        if (!double.IsFinite(resolvedRadius) || resolvedRadius <= 0 || resolvedRadius > 1000)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var profile = _accountRepository.GetUserData(contactId, Culture);
        var recipientCount = _serviceRepository.GetPromotionRecipients(contactId, resolvedRadius).Count;
        return Ok(new
        {
            recipientCount,
            eligibleCustomers = recipientCount,
            eligibleCount = recipientCount,
            potentialCustomers = recipientCount,
            potentialCustomerCount = recipientCount,
            customerCount = recipientCount,
            count = recipientCount,
            total = recipientCount,
            recipients = recipientCount,
            radiusKm = resolvedRadius,
            areaName = serviceArea?.label ?? profile?.CompanyBusinessArea,
            latitude = profile?.Lat,
            longitude = profile?.Lng,
            minRecipients = 10,
            available = recipientCount >= 10
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    public async Task<IActionResult> BeginPayment([FromBody] BeginPaymentRequest paymentDetails, CancellationToken ct)
    {
        return await CreatePaymentIntent(paymentDetails, ct);
    }
    
    private async Task<bool> DispatchPromotionAsync(PaymentIntent paidIntent, Guid providerId, Guid campaignId, CancellationToken ct)
    {
        if (paidIntent?.Metadata == null ||
            !string.Equals(paidIntent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ||
            !paidIntent.Metadata.TryGetValue("purpose", out var purpose) || purpose != "service_promotion")
            return false;

        var metadata = paidIntent.Metadata.ToDictionary(x => x.Key, x => x.Value);
        var status = metadata.GetValueOrDefault("promotion_dispatch_status") ?? "pending";
        if (string.Equals(status, "sent", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(status, "sending", StringComparison.OrdinalIgnoreCase) &&
            DateTime.TryParse(metadata.GetValueOrDefault("promotion_dispatch_started_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var startedAt) &&
            DateTime.UtcNow - startedAt < TimeSpan.FromMinutes(5))
            return true;

        if (!Guid.TryParse(metadata.GetValueOrDefault("provider_id"), out var metadataProvider) || metadataProvider != providerId ||
            !Guid.TryParse(metadata.GetValueOrDefault("campaign_id"), out var metadataCampaign) || metadataCampaign != campaignId ||
            !Guid.TryParse(metadata.GetValueOrDefault("service_id"), out var serviceId) ||
            !int.TryParse(metadata.GetValueOrDefault("recipient_count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var recipientCount) ||
            !double.TryParse(metadata.GetValueOrDefault("radius_km"), NumberStyles.Float, CultureInfo.InvariantCulture, out var radiusKm))
            return false;

        var validUntil = DateTime.TryParse(metadata.GetValueOrDefault("valid_until"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedExpiry)
            ? parsedExpiry : DateTime.UtcNow.AddDays(5);
        if (validUntil <= DateTime.UtcNow)
            return false;

        metadata["promotion_dispatch_status"] = "sending";
        metadata["promotion_dispatch_started_at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await _paymentRepository.UpdatePaymentIntentMetadataAsync(paidIntent.Id, metadata, ct);
        var sent = 0;
        try
        {
            var recipients = _serviceRepository.GetPromotionRecipients(providerId, radiusKm, recipientCount);
            if (recipients.Count == 0)
                throw new InvalidOperationException("No eligible promotion recipients are available.");
            sent = await _notificationsRepository.SendServicePromotionPushAsync(
                providerId, serviceId, recipients.Select(x => x.id),
                metadata.GetValueOrDefault("description") ?? string.Empty,
                validUntil, campaignId, Culture, ct);
            if (sent <= 0)
                throw new InvalidOperationException("No active recipient devices accepted the promotion notification.");

            metadata["promotion_dispatch_status"] = "sent";
            metadata["promotion_notifications_sent"] = sent.ToString(CultureInfo.InvariantCulture);
            metadata["promotion_dispatched_at"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            await _paymentRepository.UpdatePaymentIntentMetadataAsync(paidIntent.Id, metadata, ct);

            if (!string.IsNullOrWhiteSpace(paidIntent.CustomerId))
            {
                var campaignIntents = await _paymentRepository.ListPromotionPaymentIntentsAsync(paidIntent.CustomerId, campaignId.ToString(), ct);
                foreach (var other in campaignIntents.Where(x => x.Id != paidIntent.Id &&
                    !string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(x.Status, "canceled", StringComparison.OrdinalIgnoreCase)))
                {
                    try { await _paymentRepository.CancelPaymentIntentAsync(other.Id, ct); }
                    catch (StripeException) { }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            metadata["promotion_dispatch_status"] = "failed";
            metadata["promotion_dispatch_error"] = ex.Message.Length > 400 ? ex.Message[..400] : ex.Message;
            if (sent == 0)
            {
                try
                {
                    var refund = await _paymentRepository.RefundPaymentIntentAsync(paidIntent.Id, ct);
                    metadata["promotion_refund_status"] = "refunded";
                    metadata["promotion_refund_id"] = refund.Id;
                    metadata["promotion_dispatch_status"] = "refunded";
                    await _paymentRepository.UpdatePaymentIntentMetadataAsync(paidIntent.Id, metadata, ct);
                    return true;
                }
                catch (Exception refundError)
                {
                    metadata["promotion_refund_status"] = "failed";
                    metadata["promotion_refund_error"] = refundError.Message.Length > 400
                        ? refundError.Message[..400] : refundError.Message;
                }
            }
            await _paymentRepository.UpdatePaymentIntentMetadataAsync(paidIntent.Id, metadata, ct);
            return false;
        }
    }

    private static bool IsValidBrazilianTaxId(string digits)
    {
        if (string.IsNullOrWhiteSpace(digits) || digits.All(x => x == digits[0]))
            return false;
        var numbers = digits.Select(x => x - '0').ToArray();
        if (numbers.Length == 11)
        {
            var sum1 = 0;
            for (var i = 0; i < 9; i++) sum1 += numbers[i] * (10 - i);
            var first = 11 - (sum1 % 11);
            if (first >= 10) first = 0;
            if (numbers[9] != first) return false;

            var sum2 = 0;
            for (var i = 0; i < 10; i++) sum2 += numbers[i] * (11 - i);
            var second = 11 - (sum2 % 11);
            if (second >= 10) second = 0;
            return numbers[10] == second;
        }

        if (numbers.Length == 14)
        {
            var firstWeights = new[] { 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2 };
            var sum1 = 0;
            for (var i = 0; i < 12; i++) sum1 += numbers[i] * firstWeights[i];
            var remainder1 = sum1 % 11;
            var first = remainder1 < 2 ? 0 : 11 - remainder1;
            if (numbers[12] != first) return false;

            var secondWeights = new[] { 6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2 };
            var sum2 = 0;
            for (var i = 0; i < 13; i++) sum2 += numbers[i] * secondWeights[i];
            var remainder2 = sum2 % 11;
            var second = remainder2 < 2 ? 0 : 11 - remainder2;
            return numbers[13] == second;
        }

        return false;
    }
}
