using System.Globalization;
using Braintree;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;
using Stripe;

namespace RoyalApps.Repositories;

public interface IFinanceRepository
{
    List<FinanceItemModel> GetFinances(Guid contactId);
    RentBalanceModel GetRentBalance(Guid contactId);
    List<FinanceItemModel> GetRents(Guid contactId, bool paidOnly);
}

public interface IPaymentRepository
{
    Task<object> CreatePaymentIntentAsync(string stripeCustomerId, BeginPaymentRequest request, CancellationToken ct = default);
    Task<AcceptanceCardPaymentData> CreateAcceptanceCardPaymentIntentAsync(string stripeCustomerId, Guid providerContactId, Guid orderId, string countryName, CancellationToken ct = default);
    Task<string> CreateEphemeralKeyAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<object> CreateAcceptancePixPaymentIntentAsync(string stripeCustomerId, Guid providerContactId, Guid orderId, string countryName, AcceptancePixRequest request, CancellationToken ct = default);
    Task<AcceptancePaymentVerification> VerifyAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerContactId, Guid orderId, string countryName, CancellationToken ct = default);
    Task<AcceptancePaymentCancellation> CancelAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerContactId, Guid orderId, CancellationToken ct = default);
    Task<object> CreatePromotionPaymentIntentAsync(string stripeCustomerId, Guid providerContactId, SendServicePromotionRequest request, CancellationToken ct = default, string idempotencyKey = null);
    PromotionPriceInfo GetPromotionPriceInfo(Guid providerContactId);
    Task<Stripe.PaymentIntent> GetPromotionPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<Stripe.PaymentIntent> CancelPromotionPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<object> CreatePromotionPixPaymentIntentAsync(string stripeCustomerId, Guid providerContactId, PromotionPixRequest request, CancellationToken ct = default);
    Task<Stripe.PaymentIntent> FindSucceededPromotionPixPaymentIntentAsync(string stripeCustomerId, string campaignId, CancellationToken ct = default);
    Task<Stripe.PaymentIntent> CancelPromotionPixPaymentIntentAsync(string stripeCustomerId, string campaignId, CancellationToken ct = default);
    Task<object> ConfirmPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<object> ListPaymentMethodsAsync(string stripeCustomerId, CancellationToken ct = default);
}

public interface ICheckoutRepository
{
    Task<string> GenerateClientTokenAsync(string customerId = null);
    Task<object> CreateTransactionAsync(BraintreePaymentRequest request);
}

public class FinanceRepository : IFinanceRepository
{
    private readonly ICrmClientFactory _crmFactory;

    public FinanceRepository(ICrmClientFactory crmFactory) => _crmFactory = crmFactory;

    public List<FinanceItemModel> GetFinances(Guid contactId) => GetRents(contactId, false);

    public RentBalanceModel GetRentBalance(Guid contactId)
    {
        var items = GetRents(contactId, false);
        var balance = items.Where(i => !i.IsPaid).Sum(i => i.Amount);
        return new RentBalanceModel { Balance = balance, Currency = items.FirstOrDefault()?.Currency ?? "PLN" };
    }

    public List<FinanceItemModel> GetRents(Guid contactId, bool paidOnly)
    {
        var service = _crmFactory.CreateOrganizationService();
        var query = new QueryExpression("new_czynsze")
        {
            ColumnSet = new ColumnSet("new_czynszeid", "new_name", "new_kwota", "new_terminplatnosci", "new_oplacone"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_kontakt", ConditionOperator.Equal, contactId) }
            }
        };
        if (paidOnly)
        {
            query.Criteria.AddCondition("new_oplacone", ConditionOperator.Equal, true);
        }

        return service.RetrieveMultiple(query).Entities.Select(e => new FinanceItemModel
        {
            Id = e.Id,
            Name = e.GetAttributeValue<string>("new_name"),
            Amount = e.GetAttributeValue<Money>("new_kwota")?.Value ?? 0m,
            Currency = "PLN",
            DueDate = e.GetAttributeValue<DateTime?>("new_terminplatnosci"),
            IsPaid = e.GetAttributeValue<bool?>("new_oplacone") ?? false
        }).ToList();
    }
}

public class PaymentRepository : IPaymentRepository
{
    private readonly IConfiguration _configuration;
    private readonly ICrmClientFactory _crmFactory;

    public PaymentRepository(IConfiguration configuration, ICrmClientFactory crmFactory)
    {
        _configuration = configuration;
        _crmFactory = crmFactory;
    }

    private StripeClient CreateStripeClient()
    {
        var key = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("StripeSecretKey is not configured.");
        return new StripeClient(key);
    }

    public async Task<object> CreatePaymentIntentAsync(string stripeCustomerId, BeginPaymentRequest request, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        var options = new PaymentIntentCreateOptions
        {
            Amount = request.Amount,
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "eur" : request.Currency.ToLowerInvariant(),
            Customer = string.IsNullOrWhiteSpace(stripeCustomerId) ? null : stripeCustomerId,
            PaymentMethod = string.IsNullOrWhiteSpace(request.PaymentMethodId) ? null : request.PaymentMethodId,
            Description = request.Description,
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true }
        };

        var intent = await service.CreateAsync(options, cancellationToken: ct);
        return new
        {
            id = intent.Id,
            clientSecret = intent.ClientSecret,
            status = intent.Status,
            amount = intent.Amount,
            currency = intent.Currency
        };
    }



    private sealed record AcceptancePrice(long AmountMinor, string Currency, string ProductId, string PriceId);

    private static string ConfiguredAcceptanceProductId(string countryName)
    {
        if (string.IsNullOrWhiteSpace(countryName)) return null;
        var country = countryName.Trim();
        if (country.Equals("Brazil", StringComparison.OrdinalIgnoreCase) || country.Equals("Brasil", StringComparison.OrdinalIgnoreCase)) return "prod_ScqCtPDg6FFrTI";
        if (country.Equals("Mexico", StringComparison.OrdinalIgnoreCase) || country.Equals("México", StringComparison.OrdinalIgnoreCase)) return "prod_ScqE5gJfA4jF8T";
        if (country.Equals("Spain", StringComparison.OrdinalIgnoreCase) || country.Equals("España", StringComparison.OrdinalIgnoreCase)) return "prod_T7srRijislNbJ5";
        if (country.Equals("Canada", StringComparison.OrdinalIgnoreCase) || country.Equals("Canadá", StringComparison.OrdinalIgnoreCase)) return "prod_TZHtiV1u77TzmG";
        if (country.Equals("USA", StringComparison.OrdinalIgnoreCase) || country.Equals("United States", StringComparison.OrdinalIgnoreCase) || country.Equals("United States of America", StringComparison.OrdinalIgnoreCase)) return "prod_TZI1GDPlO6xpqk";
        if (country.Equals("Argentina", StringComparison.OrdinalIgnoreCase)) return "prod_Td0ffurGho9GcJ";
        if (country.Equals("Bolivia", StringComparison.OrdinalIgnoreCase)) return "prod_Td0l7ETJp5Xmnd";
        if (country.Equals("Chile", StringComparison.OrdinalIgnoreCase)) return "prod_Td0ohpPdvGC0dP";
        if (country.Equals("Colombia", StringComparison.OrdinalIgnoreCase) || country.Equals("Colombie", StringComparison.OrdinalIgnoreCase)) return "prod_Td0rGszawYG2Ak";
        if (country.Equals("Ecuador", StringComparison.OrdinalIgnoreCase)) return "prod_Td0tbXR2mW1cH1";
        if (country.Equals("Guyana", StringComparison.OrdinalIgnoreCase)) return "prod_Td0xSG6MNGpdpS";
        if (country.Equals("Paraguay", StringComparison.OrdinalIgnoreCase)) return "prod_Td11viscGVzs4B";
        if (country.Equals("Peru", StringComparison.OrdinalIgnoreCase) || country.Equals("Perú", StringComparison.OrdinalIgnoreCase)) return "prod_Td151XCoOp6j35";
        if (country.Equals("Suriname", StringComparison.OrdinalIgnoreCase)) return "prod_Td1AjqUnbAJCrY";
        if (country.Equals("Uruguay", StringComparison.OrdinalIgnoreCase)) return "prod_Td1DBP35O2XMhv";
        if (country.Equals("Venezuela", StringComparison.OrdinalIgnoreCase)) return "prod_Td1GOGF0oct5bY";
        return null;
    }

    private AcceptancePrice GetAcceptancePrice(string countryName)
    {
        if (string.IsNullOrWhiteSpace(countryName)) return null;
        var stripe = CreateStripeClient();
        var productsApi = new ProductService(stripe);
        Stripe.Product product = null;
        var configuredId = ConfiguredAcceptanceProductId(countryName);
        if (!string.IsNullOrWhiteSpace(configuredId))
        {
            try
            {
                var configured = productsApi.Get(configuredId);
                if (configured?.Active == true &&
                    string.Equals(configured.Description, "Acceptance of an Service Request", StringComparison.OrdinalIgnoreCase))
                    product = configured;
            }
            catch (Stripe.StripeException ex) when (ex.StripeError?.Code == "resource_missing") { }
        }

        if (product == null)
        {
            var productOptions = new ProductListOptions { Limit = 100 };
            do
            {
                var products = productsApi.List(productOptions);
                product = products.Data.FirstOrDefault(x => x.Active == true &&
                    string.Equals(x.Description, "Acceptance of an Service Request", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.UnitLabel, countryName, StringComparison.OrdinalIgnoreCase));
                if (product != null || products.Data.Count == 0) break;
                productOptions.StartingAfter = products.Data.Last().Id;
            } while (true);
        }
        if (product == null) return null;

        var pricesApi = new PriceService(stripe);
        var priceOptions = new PriceListOptions { Product = product.Id, Active = true, Limit = 100 };
        Stripe.Price price = null;
        do
        {
            var prices = pricesApi.List(priceOptions);
            price = prices.Data.FirstOrDefault(x => x.Active == true && x.Type == "one_time" &&
                (x.UnitAmountDecimal.HasValue || x.UnitAmount.HasValue));
            if (price != null || prices.Data.Count == 0) break;
            priceOptions.StartingAfter = prices.Data.Last().Id;
        } while (true);
        var amountMinor = price == null ? 0L : price.UnitAmountDecimal.HasValue
            ? (long)decimal.Truncate(price.UnitAmountDecimal.Value)
            : price.UnitAmount.GetValueOrDefault();
        return price == null || amountMinor <= 0 ? null : new AcceptancePrice(amountMinor, price.Currency, product.Id, price.Id);
    }

    private static Dictionary<string, string> AcceptanceMetadata(Guid providerContactId, Guid orderId, string countryName, string method)
        => new()
        {
            ["purpose"] = "service_request_acceptance",
            ["order_id"] = orderId.ToString(),
            ["provider_id"] = providerContactId.ToString(),
            ["country"] = countryName ?? string.Empty,
            ["method"] = method
        };

    public async Task<AcceptanceCardPaymentData> CreateAcceptanceCardPaymentIntentAsync(string stripeCustomerId, Guid providerContactId,
        Guid orderId, string countryName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId) || providerContactId == Guid.Empty || orderId == Guid.Empty)
            throw new ArgumentException("A Stripe customer, provider and order are required.");
        var price = GetAcceptancePrice(countryName);
        if (price == null) throw new InvalidOperationException("No Stripe acceptance price is configured for this country.");
        var service = new PaymentIntentService(CreateStripeClient());
        var intent = await service.CreateAsync(new PaymentIntentCreateOptions
        {
            Customer = stripeCustomerId,
            Amount = price.AmountMinor,
            Currency = price.Currency.ToLowerInvariant(),
            PaymentMethodTypes = new List<string> { "card" },
            Description = "ServiceApp service request acceptance",
            Metadata = AcceptanceMetadata(providerContactId, orderId, countryName, "card")
        }, cancellationToken: ct);
        return new AcceptanceCardPaymentData
        {
            PaymentIntentId = intent.Id,
            ClientSecret = intent.ClientSecret,
            Currency = intent.Currency?.ToUpperInvariant(),
            AmountMinor = intent.Amount,
            CustomerId = stripeCustomerId
        };
    }

    public async Task<string> CreateEphemeralKeyAsync(string stripeCustomerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
            throw new ArgumentException("A Stripe customer is required.", nameof(stripeCustomerId));
        var service = new EphemeralKeyService(CreateStripeClient());
        var key = await service.CreateAsync(new EphemeralKeyCreateOptions
        {
            Customer = stripeCustomerId,
            StripeVersion = "2020-08-27"
        }, cancellationToken: ct);
        return key?.RawJObject?["secret"]?.ToString() ?? string.Empty;
    }

    public async Task<object> CreateAcceptancePixPaymentIntentAsync(string stripeCustomerId, Guid providerContactId,
        Guid orderId, string countryName, AcceptancePixRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId) || providerContactId == Guid.Empty || orderId == Guid.Empty)
            throw new ArgumentException("A Stripe customer, provider and order are required.");
        var taxId = new string((request?.TaxId ?? string.Empty).Where(char.IsDigit).ToArray());
        if (string.IsNullOrWhiteSpace(request?.PayerName) || string.IsNullOrWhiteSpace(request.PayerEmail) ||
            !request.PayerEmail.Contains('@') || (taxId.Length != 11 && taxId.Length != 14))
            throw new ArgumentException("A valid payer name, email and CPF/CNPJ are required.");
        var price = GetAcceptancePrice(countryName);
        if (price == null) throw new InvalidOperationException("No Stripe acceptance price is configured for this country.");
        if (!string.Equals(price.Currency, "brl", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PIX is only available for BRL orders.");
        var options = new PaymentIntentCreateOptions
        {
            Amount = price.AmountMinor, Currency = "brl", Customer = stripeCustomerId,
            PaymentMethodTypes = new List<string> { "pix" }, Confirm = true,
            Description = "ServiceApp service request acceptance PIX",
            Metadata = AcceptanceMetadata(providerContactId, orderId, countryName, "pix")
        };
        options.Metadata["tax_id"] = taxId;
        options.AddExtraParam("payment_method_data[type]", "pix");
        options.AddExtraParam("payment_method_data[billing_details][name]", request.PayerName.Trim());
        options.AddExtraParam("payment_method_data[billing_details][email]", request.PayerEmail.Trim());
        var service = new PaymentIntentService(CreateStripeClient());
        var intent = await service.CreateAsync(options,
            cancellationToken: ct);
        var qr = intent.RawJObject?["next_action"]?["pix_display_qr_code"];
        return new
        {
            status = string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ? "paid" : intent.Status,
            accepted = false, paid = string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase),
            orderId, acceptanceId = intent.Id, paymentIntentId = intent.Id,
            originalAcceptanceId = request.AcceptanceId,
            pixCode = qr?["data"]?.ToString() ?? string.Empty,
            qrImageUrl = qr?["image_url_png"]?.ToString() ?? qr?["image_url_svg"]?.ToString(),
            expiresAt = qr?["expires_at"]?.ToObject<long?>(),
            currency = intent.Currency?.ToUpperInvariant(), totalAmountMinor = intent.Amount, amountCents = intent.Amount
        };
    }

    public async Task<AcceptancePaymentVerification> VerifyAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId,
        Guid providerContactId, Guid orderId, string countryName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId)) return new() { Outcome = "invalid", Message = "Stripe customer not found." };
        var price = GetAcceptancePrice(countryName);
        if (price == null) return new() { Outcome = "invalid", Message = "Acceptance price is not configured." };
        var service = new PaymentIntentService(CreateStripeClient());
        var candidates = new List<Stripe.PaymentIntent>();
        if (!string.IsNullOrWhiteSpace(acceptanceId))
        {
            try { candidates.Add(await service.GetAsync(acceptanceId.Trim(), cancellationToken: ct)); }
            catch (Stripe.StripeException) { }
        }
        var page = await service.ListAsync(new PaymentIntentListOptions { Customer = stripeCustomerId, Limit = 100 }, cancellationToken: ct);
        candidates.AddRange(page.Data);
        var matching = candidates.Where(x => x.Metadata != null &&
            x.Metadata.TryGetValue("purpose", out var purpose) && purpose == "service_request_acceptance" &&
            x.Metadata.TryGetValue("order_id", out var oid) && oid == orderId.ToString() &&
            AcceptanceBindingMatches(x, stripeCustomerId, providerContactId, orderId) &&
            x.Amount == price.AmountMinor && string.Equals(x.Currency, price.Currency, StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => x.Id).Select(g => g.First()).ToList();
        var paid = matching.FirstOrDefault(x => string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase));
        if (paid != null) return new() { Outcome = "paid", PaymentIntentId = paid.Id };
        var pending = matching.FirstOrDefault(x => new[] { "requires_payment_method", "requires_confirmation", "requires_action", "processing" }.Contains(x.Status, StringComparer.OrdinalIgnoreCase));
        if (pending != null)
            return new() { Outcome = "pending", PaymentIntentId = pending.Id, Message = "Payment not completed yet." };
        if (string.IsNullOrWhiteSpace(acceptanceId))
            return new() { Outcome = "pending", Message = "Payment not completed yet." };
        return new() { Outcome = "invalid", Message = "No matching acceptance payment was found." };
    }

    public async Task<AcceptancePaymentCancellation> CancelAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId,
        Guid providerContactId, Guid orderId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
            return new() { Success = false, Status = "invalid", Message = "Stripe customer not found." };

        var service = new PaymentIntentService(CreateStripeClient());
        var resultStatus = "canceled";
        if (!string.IsNullOrWhiteSpace(acceptanceId))
        {
            Stripe.PaymentIntent given;
            try
            {
                given = await service.GetAsync(acceptanceId.Trim(), cancellationToken: ct);
            }
            catch (Stripe.StripeException)
            {
                return new() { Success = false, Status = "not_found", Message = "Acceptance payment not found." };
            }

            if (!AcceptanceBindingMatches(given, stripeCustomerId, providerContactId, orderId))
                return new() { Success = false, Status = "invalid", Message = "The acceptance payment does not match this order." };

            resultStatus = await CancelIfCancelableAsync(service, given, ct);
        }

        // Match the legacy best-effort cleanup: cancel any other payable intent
        // for the same provider/order, but never undo an already succeeded payment.
        try
        {
            var page = await service.ListAsync(new PaymentIntentListOptions
            {
                Customer = stripeCustomerId,
                Limit = 100
            }, cancellationToken: ct);
            foreach (var intent in page.Data)
            {
                if (string.Equals(intent.Id, acceptanceId, StringComparison.OrdinalIgnoreCase)) continue;
                if (AcceptanceBindingMatches(intent, stripeCustomerId, providerContactId, orderId))
                    await CancelIfCancelableAsync(service, intent, ct);
            }
        }
        catch
        {
            // Extra-intent cleanup must not fail cancellation of the requested intent.
        }

        return new() { Success = true, Status = resultStatus };
    }

    private static bool AcceptanceBindingMatches(Stripe.PaymentIntent intent, string stripeCustomerId,
        Guid providerContactId, Guid orderId)
    {
        if (intent?.Metadata == null ||
            !intent.Metadata.TryGetValue("purpose", out var purpose) ||
            !string.Equals(purpose, "service_request_acceptance", StringComparison.OrdinalIgnoreCase) ||
            !intent.Metadata.TryGetValue("order_id", out var metadataOrderId) ||
            !string.Equals(metadataOrderId, orderId.ToString(), StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(intent.CustomerId) && !string.IsNullOrWhiteSpace(stripeCustomerId) &&
            !string.Equals(intent.CustomerId, stripeCustomerId, StringComparison.OrdinalIgnoreCase))
            return false;

        if (intent.Metadata.TryGetValue("provider_id", out var metadataProviderId) &&
            !string.IsNullOrWhiteSpace(metadataProviderId))
            return string.Equals(metadataProviderId, providerContactId.ToString(), StringComparison.OrdinalIgnoreCase);

        return !string.IsNullOrWhiteSpace(intent.CustomerId) && !string.IsNullOrWhiteSpace(stripeCustomerId) &&
            string.Equals(intent.CustomerId, stripeCustomerId, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> CancelIfCancelableAsync(PaymentIntentService service, Stripe.PaymentIntent intent,
        CancellationToken ct)
    {
        if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase)) return "succeeded";
        if (string.Equals(intent.Status, "canceled", StringComparison.OrdinalIgnoreCase)) return "canceled";
        try
        {
            var canceled = await service.CancelAsync(intent.Id, cancellationToken: ct);
            return string.IsNullOrWhiteSpace(canceled?.Status) ? "canceled" : canceled.Status;
        }
        catch (Stripe.StripeException)
        {
            return intent.Status;
        }
    }

    public PromotionPriceInfo GetPromotionPriceInfo(Guid providerContactId)
    {
        var crm = _crmFactory.CreateOrganizationService();
        var provider = crm.Retrieve("contact", providerContactId, new ColumnSet("new_kraj"));
        var countryName = provider.GetAttributeValue<EntityReference>("new_kraj")?.Name;
        if (string.IsNullOrWhiteSpace(countryName)) return null;

        var stripe = CreateStripeClient();
        var productsApi = new ProductService(stripe);
        var productOptions = new ProductListOptions { Limit = 100 };
        Stripe.Product product = null;
        do
        {
            var products = productsApi.List(productOptions);
            product = products.Data.FirstOrDefault(x => x.Active == true &&
                string.Equals(x.Description, "Service Promotion", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.UnitLabel, countryName, StringComparison.OrdinalIgnoreCase));
            if (product != null || products.Data.Count == 0) break;
            productOptions.StartingAfter = products.Data.Last().Id;
        } while (true);
        if (product == null) return null;

        var pricesApi = new PriceService(stripe);
        var priceOptions = new PriceListOptions { Limit = 100 };
        priceOptions.AddExpand("data.product");
        Stripe.Price price = null;
        do
        {
            var prices = pricesApi.List(priceOptions);
            price = prices.Data.FirstOrDefault(x => x.Active == true && x.Product?.Id == product.Id);
            if (price != null || prices.Data.Count == 0) break;
            priceOptions.StartingAfter = prices.Data.Last().Id;
        } while (true);
        if (price == null) return null;

        var currency = (price.Currency ?? string.Empty).ToLowerInvariant();
        var zeroDecimal = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "bif", "clp", "djf", "gnf", "jpy", "kmf", "krw", "mga", "pyg", "rwf", "ugx", "vnd", "vuv", "xaf", "xof", "xpf" };
        var unitAmount = price.UnitAmountDecimal.HasValue ? price.UnitAmountDecimal.Value : Convert.ToDecimal(price.UnitAmount.GetValueOrDefault());
        return new PromotionPriceInfo
        {
            UnitAmountMinor = Convert.ToInt64(decimal.Round(unitAmount, 0, MidpointRounding.AwayFromZero)),
            Currency = currency,
            PriceId = price.Id,
            ProductId = product.Id,
            CountryName = countryName,
            CurrencyDecimals = zeroDecimal.Contains(currency) ? 0 : 2
        };
    }

    public async Task<object> CreatePromotionPaymentIntentAsync(string stripeCustomerId, Guid providerContactId,
        SendServicePromotionRequest request, CancellationToken ct = default, string idempotencyKey = null)
    {
        if (providerContactId == Guid.Empty || !request.ServiceTypeId.HasValue || request.ServiceTypeId.Value == Guid.Empty)
            throw new ArgumentException("A provider and service type are required for a promotion.");

        var validUntil = DateTime.UtcNow.AddDays(5);
        var metadata = new Dictionary<string, string>
        {
            ["purpose"] = "service_promotion",
            ["provider_id"] = providerContactId.ToString(),
            ["service_id"] = request.ServiceTypeId.Value.ToString(),
            ["description"] = request.Message ?? string.Empty,
            ["radius_km"] = Math.Max(0, request.RadiusKm).ToString(CultureInfo.InvariantCulture),
            ["valid_until"] = validUntil.ToString("O", CultureInfo.InvariantCulture)
        };
        if (request.MaxRecipients.HasValue)
            metadata["max_recipients"] = request.MaxRecipients.Value.ToString(CultureInfo.InvariantCulture);

        var service = new PaymentIntentService(CreateStripeClient());
        var intent = await service.CreateAsync(new PaymentIntentCreateOptions
        {
            Amount = request.Amount,
            Currency = string.IsNullOrWhiteSpace(request.Currency) ? "eur" : request.Currency.ToLowerInvariant(),
            Customer = string.IsNullOrWhiteSpace(stripeCustomerId) ? null : stripeCustomerId,
            Description = "ServiceApp Promotion",
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true },
            Metadata = metadata
        }, requestOptions: string.IsNullOrWhiteSpace(idempotencyKey) ? null : new RequestOptions { IdempotencyKey = idempotencyKey }, cancellationToken: ct);

        return new
        {
            id = intent.Id,
            clientSecret = intent.ClientSecret,
            status = intent.Status,
            amount = intent.Amount,
            currency = intent.Currency,
            validUntil
        };
    }


    public async Task<object> CreatePromotionPixPaymentIntentAsync(string stripeCustomerId, Guid providerContactId,
        PromotionPixRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId) || providerContactId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.CampaignId))
            throw new ArgumentException("A provider, Stripe customer and promotion campaign are required.");

        var stripe = CreateStripeClient();
        var paymentIntents = new PaymentIntentService(stripe);
        var campaign = await paymentIntents.GetAsync(request.CampaignId, cancellationToken: ct);
        if (campaign.Metadata == null ||
            !campaign.Metadata.TryGetValue("purpose", out var purpose) ||
            !string.Equals(purpose, "service_promotion", StringComparison.Ordinal) ||
            !campaign.Metadata.TryGetValue("provider_id", out var ownerId) ||
            !string.Equals(ownerId, providerContactId.ToString(), StringComparison.Ordinal) ||
            !string.Equals(campaign.CustomerId, stripeCustomerId, StringComparison.Ordinal))
            throw new InvalidOperationException("The promotion campaign does not belong to this provider.");

        if (!string.Equals(campaign.Currency, "brl", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PIX is only available for BRL promotion campaigns.");
        if (campaign.Amount <= 0 || string.Equals(campaign.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(campaign.Status, "canceled", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The promotion campaign is not payable.");

        var metadata = campaign.Metadata.ToDictionary(x => x.Key, x => x.Value);
        metadata["promotion_campaign_id"] = campaign.Id;
        metadata["method"] = "pix";
        metadata["tax_id"] = request.TaxId ?? string.Empty;
        var options = new PaymentIntentCreateOptions
        {
            Amount = campaign.Amount,
            Currency = "brl",
            Customer = stripeCustomerId,
            PaymentMethodTypes = new List<string> { "pix" },
            Confirm = true,
            Description = "ServiceApp Promotion PIX",
            Metadata = metadata
        };
        options.AddExtraParam("payment_method_data[type]", "pix");
        options.AddExtraParam("payment_method_data[billing_details][name]",
            string.IsNullOrWhiteSpace(request.PayerName) ? "ServiceApp User" : request.PayerName.Trim());
        if (!string.IsNullOrWhiteSpace(request.PayerEmail))
            options.AddExtraParam("payment_method_data[billing_details][email]", request.PayerEmail.Trim());

        var pixIntent = await paymentIntents.CreateAsync(options,
            requestOptions: new RequestOptions { IdempotencyKey = "serviceapp-promotion-pix-" + campaign.Id },
            cancellationToken: ct);
        var display = pixIntent.RawJObject?["next_action"]?["pix_display_qr_code"];
        return new
        {
            id = pixIntent.Id,
            campaignId = campaign.Id,
            status = pixIntent.Status,
            pixCode = display?["data"]?.ToString() ?? string.Empty,
            qrImageUrl = display?["image_url_png"]?.ToString() ?? display?["image_url_svg"]?.ToString(),
            expiresAt = display?["expires_at"]?.ToObject<long?>(),
            amount = pixIntent.Amount,
            currency = pixIntent.Currency
        };
    }

    public async Task<Stripe.PaymentIntent> FindSucceededPromotionPixPaymentIntentAsync(
        string stripeCustomerId, string campaignId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId) || string.IsNullOrWhiteSpace(campaignId)) return null;
        var service = new PaymentIntentService(CreateStripeClient());
        var page = await service.ListAsync(new PaymentIntentListOptions
        {
            Customer = stripeCustomerId,
            Limit = 100
        }, cancellationToken: ct);
        return page.Data.FirstOrDefault(intent =>
            string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) &&
            intent.Metadata != null &&
            intent.Metadata.TryGetValue("purpose", out var purpose) &&
            string.Equals(purpose, "service_promotion", StringComparison.Ordinal) &&
            intent.Metadata.TryGetValue("promotion_campaign_id", out var originalId) &&
            string.Equals(originalId, campaignId, StringComparison.Ordinal));
    }

    public async Task<Stripe.PaymentIntent> CancelPromotionPixPaymentIntentAsync(
        string stripeCustomerId, string campaignId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId) || string.IsNullOrWhiteSpace(campaignId)) return null;
        var service = new PaymentIntentService(CreateStripeClient());
        var page = await service.ListAsync(new PaymentIntentListOptions
        {
            Customer = stripeCustomerId,
            Limit = 100
        }, cancellationToken: ct);
        var pixIntent = page.Data.FirstOrDefault(intent =>
            intent.Metadata != null &&
            intent.Metadata.TryGetValue("purpose", out var purpose) &&
            string.Equals(purpose, "service_promotion", StringComparison.Ordinal) &&
            intent.Metadata.TryGetValue("promotion_campaign_id", out var originalId) &&
            string.Equals(originalId, campaignId, StringComparison.Ordinal));
        if (pixIntent == null ||
            string.Equals(pixIntent.Status, "canceled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(pixIntent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            return pixIntent;

        var cancelable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "requires_payment_method", "requires_confirmation", "requires_action", "requires_capture" };
        if (!cancelable.Contains(pixIntent.Status ?? string.Empty)) return pixIntent;
        return await service.CancelAsync(pixIntent.Id, cancellationToken: ct);
    }

    public async Task<Stripe.PaymentIntent> GetPromotionPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        return await service.GetAsync(paymentIntentId, cancellationToken: ct);
    }

    public async Task<Stripe.PaymentIntent> CancelPromotionPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        return await service.CancelAsync(paymentIntentId, cancellationToken: ct);
    }

    public async Task<object> ConfirmPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        var intent = await service.ConfirmAsync(paymentIntentId, cancellationToken: ct);
        return new { id = intent.Id, status = intent.Status };
    }

    public async Task<object> ListPaymentMethodsAsync(string stripeCustomerId, CancellationToken ct = default)
    {
        var service = new PaymentMethodService(CreateStripeClient());
        var list = await service.ListAsync(new PaymentMethodListOptions
        {
            Customer = stripeCustomerId,
            Type = "card"
        }, cancellationToken: ct);

        return list.Data.Select(pm => new
        {
            id = pm.Id,
            brand = pm.Card?.Brand,
            last4 = pm.Card?.Last4,
            expMonth = pm.Card?.ExpMonth,
            expYear = pm.Card?.ExpYear
        }).ToList();
    }
}

public class CheckoutRepository : ICheckoutRepository
{
    private readonly IConfiguration _configuration;

    public CheckoutRepository(IConfiguration configuration) => _configuration = configuration;

    private BraintreeGateway CreateGateway()
    {
        var merchantId = _configuration["AppSettings:BraintreeMerchantId"];
        var publicKey = _configuration["AppSettings:BraintreePublicKey"];
        var privateKey = _configuration["AppSettings:BraintreePrivateKey"];
        var envName = _configuration["AppSettings:BraintreeEnvironment"] ?? "Sandbox";
        var env = string.Equals(envName, "Production", StringComparison.OrdinalIgnoreCase)
            ? Braintree.Environment.PRODUCTION
            : Braintree.Environment.SANDBOX;

        if (string.IsNullOrWhiteSpace(merchantId) || merchantId.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Braintree credentials are not configured.");

        return new BraintreeGateway(env, merchantId, publicKey, privateKey);
    }

    public async Task<string> GenerateClientTokenAsync(string customerId = null)
    {
        var gateway = CreateGateway();
        var req = string.IsNullOrWhiteSpace(customerId)
            ? new ClientTokenRequest()
            : new ClientTokenRequest { CustomerId = customerId };
        return await gateway.ClientToken.GenerateAsync(req);
    }

    public async Task<object> CreateTransactionAsync(BraintreePaymentRequest request)
    {
        var gateway = CreateGateway();
        var result = await gateway.Transaction.SaleAsync(new TransactionRequest
        {
            Amount = request.Amount,
            PaymentMethodNonce = request.Nonce,
            CustomerId = request.CustomerId,
            Options = new TransactionOptionsRequest { SubmitForSettlement = true }
        });

        return new
        {
            isSuccess = result.IsSuccess(),
            transactionId = result.Target?.Id,
            message = result.Message
        };
    }
}
