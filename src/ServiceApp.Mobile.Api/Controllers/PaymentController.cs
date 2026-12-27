using System.Net;
using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Newtonsoft.Json.Linq;
using RoyalApps.Areas.api.Models.NotificationsModel;
using RoyalApps.Infrastructure.Crm;
using Stripe;
using AccountType = RoyalApps.Areas.api.Models.AccountModel.AccountType;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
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
    private readonly ICrmClientFactory _crmFactory;
    private readonly ICampaignNotificationsRepository _campaignNotificationsRepository;

    public PaymentController(
        IPaymentRepository paymentRepository,
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        ICrmClientFactory crmFactory,
        ICampaignNotificationsRepository campaignNotificationsRepository)
    {
        _paymentRepository = paymentRepository;
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _crmFactory = crmFactory;
        _campaignNotificationsRepository = campaignNotificationsRepository;
    }

    private async Task<string> GetStripeCustomerIdAsync(CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId)) return null;

        // Always resolve through the account repository so stale Stripe
        // customer IDs are checked and repaired before a payment is created.
        return await _accountRepository.AddUserToStripeAsync(contactId, ct);
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/create-payment-intent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] BeginPaymentRequest request, CancellationToken ct)
    {
        if (request == null || request.Amount <= 0)
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var customerId = await GetStripeCustomerIdAsync(ct);
        var result = await _paymentRepository.CreatePaymentIntentAsync(customerId, request, ct);
        return Ok(result);
    }

    [HttpPost]
    [ApiAuthorize]
    [Route("/api/Payment/use-payment-intent/{paymentIntentId}")]
    public async Task<IActionResult> UsePaymentIntent([FromRoute] string paymentIntentId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            return ErrorResponse(CommonConsts.E502, HttpStatusCode.BadRequest);

        var result = await _paymentRepository.ConfirmPaymentIntentAsync(paymentIntentId, ct);
        return Ok(result);
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/create-promotion-payment-intent")]
    public async Task<IActionResult> CreatePromotionPaymentIntent([FromBody] SendServicePromotionRequest request, CancellationToken ct)
    {
        if (request == null || !request.ServiceTypeId.HasValue || request.ServiceTypeId.Value == Guid.Empty
            || request.RadiusKm < 1 || request.RadiusKm > 50
            || (request.MaxRecipients.HasValue && (request.MaxRecipients.Value < 1 || request.MaxRecipients.Value > 10000)))
            return BadRequest(new { status = "invalid", message = "A service type, radius from 1 to 50 km and valid recipient limit are required." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId) || providerContactId == Guid.Empty)
            return Unauthorized();

        try
        {
            var service = _crmFactory.CreateOrganizationService();
            var provider = service.Retrieve("contact", providerContactId,
                new ColumnSet("new_kraj", "new_latgeo", "new_lnggeo", "firstname", "lastname"));
            var countryRef = provider.GetAttributeValue<EntityReference>("new_kraj");
            if (countryRef == null) return BadRequest(new { status = "country_unavailable" });
            var country = service.Retrieve(countryRef.LogicalName, countryRef.Id, new ColumnSet("new_name", "name"));
            var countryName = country.GetAttributeValue<string>("new_name") ?? country.GetAttributeValue<string>("name") ?? countryRef.Name;
            if (string.IsNullOrWhiteSpace(countryName)) return BadRequest(new { status = "country_unavailable" });

            var subject = service.Retrieve("subject", request.ServiceTypeId.Value, new ColumnSet("title"));
            var serviceName = subject.GetAttributeValue<string>("title");
            if (string.IsNullOrWhiteSpace(serviceName)) return BadRequest(new { status = "service_unavailable" });

            var stripe = CreateStripeClient();
            var productsService = new ProductService(stripe);
            Product promotionProduct = null;
            var productOptions = new ProductListOptions { Limit = 100, Active = true };
            do
            {
                var products = await productsService.ListAsync(productOptions, cancellationToken: ct);
                promotionProduct = products.Data.FirstOrDefault(x =>
                    string.Equals(x.Description, "Service Promotion", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.UnitLabel, countryName, StringComparison.OrdinalIgnoreCase));
                if (promotionProduct != null || !products.HasMore) break;
                productOptions.StartingAfter = products.Data.LastOrDefault()?.Id;
            } while (!string.IsNullOrWhiteSpace(productOptions.StartingAfter));

            if (promotionProduct == null)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { status = "promotion_price_unavailable" });

            var pricesService = new PriceService(stripe);
            Price promotionPrice = null;
            var priceOptions = new PriceListOptions { Limit = 100, Active = true, Product = promotionProduct.Id };
            do
            {
                var prices = await pricesService.ListAsync(priceOptions, cancellationToken: ct);
                promotionPrice = prices.Data.FirstOrDefault(x => x.Active == true && x.UnitAmount.HasValue);
                if (promotionPrice != null || !prices.HasMore) break;
                priceOptions.StartingAfter = prices.Data.LastOrDefault()?.Id;
            } while (!string.IsNullOrWhiteSpace(priceOptions.StartingAfter));

            if (promotionPrice?.UnitAmount == null || promotionPrice.UnitAmount <= 0)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { status = "promotion_price_unavailable" });

            var customerId = await GetStripeCustomerIdAsync(ct);
            if (string.IsNullOrWhiteSpace(customerId)) return StatusCode(502, new { status = "customer_unavailable" });
            var validUntil = DateTime.UtcNow.AddDays(5);
            var promotionId = Guid.NewGuid();
            var description = (request.Message ?? string.Empty).Trim();
            if (description.Length > 500) description = description.Substring(0, 500);
            var metadata = new Dictionary<string, string>
            {
                ["purpose"] = "service_promotion",
                ["promotion_id"] = promotionId.ToString("D"),
                ["provider_id"] = providerContactId.ToString("D"),
                ["service_id"] = request.ServiceTypeId.Value.ToString("D"),
                ["service_name"] = serviceName,
                ["provider_name"] = string.Join(" ", new[] { provider.GetAttributeValue<string>("firstname"), provider.GetAttributeValue<string>("lastname") }.Where(x => !string.IsNullOrWhiteSpace(x))),
                ["description"] = description,
                ["radius_km"] = request.RadiusKm.ToString(CultureInfo.InvariantCulture),
                ["valid_until"] = validUntil.ToString("O", CultureInfo.InvariantCulture),
                ["amount_minor"] = promotionPrice.UnitAmount.Value.ToString(CultureInfo.InvariantCulture),
                ["currency"] = promotionPrice.Currency,
                ["country"] = countryName,
                ["price_id"] = promotionPrice.Id
            };
            if (request.MaxRecipients.HasValue) metadata["max_recipients"] = request.MaxRecipients.Value.ToString(CultureInfo.InvariantCulture);

            // Do not create a chargeable PaymentIntent unless the provider has a deliverable audience.
            var recipientsCount = GetPromotionRecipients(providerContactId, request.RadiusKm, request.MaxRecipients).Count;
            if (recipientsCount < 1)
                return Conflict(new { status = "audience_unavailable", recipientCount = 0, message = "No eligible recipients were found in this service area." });

            var intent = await new PaymentIntentService(stripe).CreateAsync(new PaymentIntentCreateOptions
            {
                Amount = promotionPrice.UnitAmount.Value,
                Currency = promotionPrice.Currency,
                Customer = customerId,
                PaymentMethodTypes = new List<string> { "card" },
                Description = "ServiceApp Promotion",
                Metadata = metadata
            }, cancellationToken: ct);
            return Ok(new
            {
                id = intent.Id,
                clientSecret = intent.ClientSecret,
                status = intent.Status,
                amount = intent.Amount,
                currency = intent.Currency,
                promotionId,
                recipientsCount,
                validUntil
            });
        }
        catch (StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "stripe_error" });
        }
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/verify-promotion-payment")]
    public async Task<IActionResult> VerifyPromotionPayment([FromBody] JObject request, CancellationToken ct)
    {
        var promotionId = request?["promotionId"]?.Value<string>();
        var paymentIntentId = request?["paymentIntentId"]?.Value<string>();
        if (!Guid.TryParse(promotionId, out var requestedPromotionId) || string.IsNullOrWhiteSpace(paymentIntentId))
            return BadRequest(new { status = "invalid", paid = false });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId) || providerContactId == Guid.Empty)
            return Unauthorized();

        try
        {
            var customerId = await GetStripeCustomerIdAsync(ct);
            if (string.IsNullOrWhiteSpace(customerId))
                return StatusCode(StatusCodes.Status502BadGateway, new { status = "customer_unavailable", paid = false });

            var intent = await new PaymentIntentService(CreateStripeClient()).GetAsync(paymentIntentId, cancellationToken: ct);
            var metadata = intent.Metadata;
            if (metadata == null
                || !metadata.TryGetValue("purpose", out var purpose) || purpose != "service_promotion"
                || !metadata.TryGetValue("promotion_id", out var metadataPromotionId) || metadataPromotionId != requestedPromotionId.ToString("D")
                || !metadata.TryGetValue("provider_id", out var metadataProviderId) || metadataProviderId != providerContactId.ToString("D")
                || !string.Equals(intent.CustomerId, customerId, StringComparison.Ordinal))
                return NotFound(new { status = "not_found", paid = false });

            if (!string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase)
                || intent.AmountReceived != intent.Amount || intent.Amount <= 0)
                return Conflict(new { status = "payment_pending", paid = false, promotionId = requestedPromotionId });

            await ProcessPaidPromotionAsync(intent, ct);
            return Ok(new { status = "paid", paid = true, promotionId = requestedPromotionId });
        }
        catch (StripeException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { status = "stripe_error", paid = false });
        }
        catch (Exception)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { status = "activation_failed", paid = false });
        }
    }

    [HttpPost]
    [AllowAnonymous]
    [Route("/api/Payment/webhook")]
    public async Task<IActionResult> StripeWebhook(CancellationToken ct)
    {
        var webhookSecret = HttpContext.RequestServices.GetRequiredService<IConfiguration>()["AppSettings:StripeWebhookSecret"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripeWebhookSecret")
            ?? Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET");
        if (string.IsNullOrWhiteSpace(webhookSecret))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { received = false, error = "Stripe webhook signing secret is not configured." });

        string payload;
        using (var reader = new StreamReader(Request.Body))
            payload = await reader.ReadToEndAsync(ct);

        JObject eventPayload;
        try
        {
            EventUtility.ConstructEvent(payload, Request.Headers["Stripe-Signature"].ToString(),
                webhookSecret, throwOnApiVersionMismatch: false);
            eventPayload = JObject.Parse(payload);
        }
        catch (Exception)
        {
            return BadRequest(new { received = false, error = "Invalid Stripe webhook signature or payload." });
        }

        if (!string.Equals((string)eventPayload["type"], "payment_intent.succeeded", StringComparison.Ordinal))
            return Ok(new { received = true });

        var paymentIntentId = (string)eventPayload["data"]?["object"]?["id"];
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            return BadRequest(new { received = false, error = "Stripe event does not contain a PaymentIntent ID." });

        try
        {
            // Retrieve the canonical object from Stripe. This avoids relying
            // on deserializing webhook objects created with a newer API version.
            var intent = await new PaymentIntentService(CreateStripeClient()).GetAsync(paymentIntentId, cancellationToken: ct);
            if (intent.Metadata == null
                || !intent.Metadata.TryGetValue("purpose", out var purpose)
                || !string.Equals(purpose, "service_promotion", StringComparison.Ordinal))
                return Ok(new { received = true });

            await ProcessPaidPromotionAsync(intent, ct);
            return Ok(new { received = true });
        }
        catch (Exception)
        {
            // Return a retryable response. Campaign creation is idempotent by
            // the promotion ID stored in the signed PaymentIntent metadata.
            return StatusCode(StatusCodes.Status500InternalServerError, new { received = false, error = "Promotion activation failed; Stripe may retry." });
        }
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/list-payment-methods")]
    public async Task<IActionResult> GetListPaymentMethods(CancellationToken ct)
    {
        var customerId = await GetStripeCustomerIdAsync(ct);
        if (string.IsNullOrWhiteSpace(customerId))
            return Ok(Array.Empty<object>());

        var result = await _paymentRepository.ListPaymentMethodsAsync(customerId, ct);
        return Ok(result);
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/info-credit-card")]
    public IActionResult GetPriceInfo()
    {
        return Ok(new { currency = "eur" });
    }

    [HttpGet]
    [ApiAuthorize]
    [Route("/api/Payment/promotion-policy")]
    public IActionResult GetPromotionPolicy()
    {
        return Ok(new
        {
            enabled = true,
            minRadiusKm = 1,
            maxRadiusKm = 50,
            defaultRadiusKm = 10,
            currency = "EUR"
        });
    }

    [HttpGet]
    [ApiAuthorize(AccountType.ServiceProvider)]
    [Route("/api/Payment/promotion-audience")]
    public IActionResult GetPromotionAudience([FromQuery] double radius = 10, [FromQuery] double? latitude = null, [FromQuery] double? longitude = null)
    {
        radius = Math.Clamp(radius, 1, 50);
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var providerContactId) || providerContactId == Guid.Empty)
            return Unauthorized();

        var recipientCount = GetPromotionRecipients(providerContactId, radius, null).Count;
        return Ok(new
        {
            recipients = recipientCount,
            recipientCount,
            eligibleCustomers = recipientCount,
            radiusKm = radius,
            density = recipientCount >= 100 ? "high" : recipientCount >= 25 ? "medium" : "low",
            available = recipientCount > 0
        });
    }

    [HttpPost]
    [ApiAuthorize(AccountType.ServiceProvider)]
    public async Task<IActionResult> BeginPayment([FromBody] BeginPaymentRequest paymentDetails, CancellationToken ct)
    {
        return await CreatePaymentIntent(paymentDetails, ct);
    }

    private StripeClient CreateStripeClient()
    {
        var key = HttpContext.RequestServices.GetRequiredService<IConfiguration>()["AppSettings:StripeSecretKey"]
            ?? HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Stripe:SecretKey"]
            ?? Environment.GetEnvironmentVariable("AppSettings__StripeSecretKey")
            ?? Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(key) || key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stripe secret key is not configured.");
        return new StripeClient(key);
    }

    private static double? ReadCoordinate(Entity entity, string field)
    {
        if (!entity.Attributes.TryGetValue(field, out var raw) || raw == null) return null;
        if (raw is double d) return d;
        if (raw is decimal m) return (double)m;
        var text = Convert.ToString(raw, CultureInfo.InvariantCulture)?.Trim().Replace(',', '.');
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private List<Guid> GetPromotionRecipients(Guid providerContactId, double radiusKm, int? maxRecipients)
    {
        var service = _crmFactory.CreateOrganizationService();
        var provider = service.Retrieve("contact", providerContactId, new ColumnSet("new_latgeo", "new_lnggeo"));
        var originLat = ReadCoordinate(provider, "new_latgeo");
        var originLng = ReadCoordinate(provider, "new_lnggeo");
        if (!originLat.HasValue || !originLng.HasValue) return new List<Guid>();

        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid", "new_latgeo", "new_lnggeo"),
            Criteria = new FilterExpression(LogicalOperator.And)
        };
        query.Criteria.AddCondition("contactid", ConditionOperator.NotEqual, providerContactId);
        query.Criteria.AddCondition("new_latgeo", ConditionOperator.NotNull);
        query.Criteria.AddCondition("new_lnggeo", ConditionOperator.NotNull);
        var matches = new List<(Guid Id, double Distance)>();
        foreach (var contact in service.RetrieveMultiple(query).Entities)
        {
            var lat = ReadCoordinate(contact, "new_latgeo");
            var lng = ReadCoordinate(contact, "new_lnggeo");
            if (!lat.HasValue || !lng.HasValue) continue;
            const double earthRadiusKm = 6371.0088;
            var dLat = (lat.Value - originLat.Value) * Math.PI / 180d;
            var dLng = (lng.Value - originLng.Value) * Math.PI / 180d;
            var a = Math.Pow(Math.Sin(dLat / 2d), 2d)
                + Math.Cos(originLat.Value * Math.PI / 180d) * Math.Cos(lat.Value * Math.PI / 180d)
                * Math.Pow(Math.Sin(dLng / 2d), 2d);
            var distance = earthRadiusKm * 2d * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1d - a));
            if (distance <= radiusKm) matches.Add((contact.Id, distance));
        }
        var ordered = matches.OrderBy(x => x.Distance);
        if (maxRecipients.HasValue) ordered = ordered.Take(maxRecipients.Value).OrderBy(x => x.Distance);
        return ordered.Select(x => x.Id).ToList();
    }

    private async Task ProcessPaidPromotionAsync(PaymentIntent intent, CancellationToken ct)
    {
        var metadata = intent.Metadata;
        string Read(string key) => metadata.TryGetValue(key, out var value) ? value : null;
        if (!Guid.TryParse(Read("promotion_id"), out var promotionId)
            || !Guid.TryParse(Read("provider_id"), out var providerId)
            || !Guid.TryParse(Read("service_id"), out var serviceId)
            || !double.TryParse(Read("radius_km"), NumberStyles.Float, CultureInfo.InvariantCulture, out var radius)
            || radius < 1 || radius > 50
            || !long.TryParse(Read("amount_minor"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var expectedAmount)
            || expectedAmount <= 0
            || !string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase)
            || intent.AmountReceived != expectedAmount
            || intent.Amount != expectedAmount
            || !string.Equals(intent.Currency, Read("currency"), StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(intent.CustomerId))
            throw new InvalidOperationException("Promotion PaymentIntent metadata or paid amount is invalid.");

        var recipients = GetPromotionRecipients(providerId, radius,
            int.TryParse(Read("max_recipients"), out var max) && max > 0 ? max : null);
        if (recipients.Count == 0) return;

        var providerName = Read("provider_name") ?? "Service provider";
        var serviceName = Read("service_name") ?? "Service";
        var description = Read("description") ?? string.Empty;
        var validUntil = Read("valid_until") ?? DateTime.UtcNow.AddDays(5).ToString("O", CultureInfo.InvariantCulture);
        var deepLink = "serviceapp://service-promotion?promotionId=" + Uri.EscapeDataString(promotionId.ToString("D"))
            + "&serviceId=" + Uri.EscapeDataString(serviceId.ToString("D"))
            + "&providerId=" + Uri.EscapeDataString(providerId.ToString("D"))
            + "&providerName=" + Uri.EscapeDataString(providerName)
            + "&serviceName=" + Uri.EscapeDataString(serviceName)
            + "&description=" + Uri.EscapeDataString(description)
            + "&validUntil=" + Uri.EscapeDataString(validUntil);

        await _campaignNotificationsRepository.CreateCampaignAsync(new CreateNotificationCampaignRequest
        {
            CampaignId = promotionId,
            Title = (providerName + ": " + serviceName).Length > 120 ? (providerName + ": " + serviceName).Substring(0, 120) : providerName + ": " + serviceName,
            Message = string.IsNullOrWhiteSpace(description) ? "A service provider is promoting a service near you." : description,
            Language = "all",
            DeepLink = deepLink,
            Audience = "contacts",
            ContactIds = recipients,
            Platform = "all"
        }, ct);
    }

}
