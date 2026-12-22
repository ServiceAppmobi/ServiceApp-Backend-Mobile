using Braintree;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Areas.API.Models;
using RoyalApps.Infrastructure.Crm;
using Stripe;
using Newtonsoft.Json.Linq;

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
    Task<object> ConfirmPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<object> ListPaymentMethodsAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<bool> DeleteFirstPaymentMethodAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<StripePriceInfo> GetPriceInfoAsync(string countryName, string stripeCustomerId, CancellationToken ct = default);
    Task<StripePriceInfo> GetPromotionPriceInfoAsync(string countryName, CancellationToken ct = default);
    Task<PaymentIntent> CreateAcceptancePaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, CancellationToken ct = default);
    Task<string> CreateEphemeralKeyAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<SetupIntent> CreateSetupIntentAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<object> CreateAndConfirmPaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, string paymentMethodId, CancellationToken ct = default);
    Task<AcceptanceVerifyResult> VerifyAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerId, Guid orderId, string countryName, CancellationToken ct = default);
    Task<AcceptanceCancelResult> CancelAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerId, Guid orderId, CancellationToken ct = default);
    Task<AcceptancePixData> CreateAcceptancePixPaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, string payerName, string payerEmail, string taxId, CancellationToken ct = default);
}public interface ICheckoutRepository
{
    Task<string> GenerateClientTokenAsync(string customerId = null);
    Task<object> CreateTransactionAsync(BraintreePaymentRequest request);
    Task<object> GetTransactionHistoryAsync(string customerId);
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

    public PaymentRepository(IConfiguration configuration) => _configuration = configuration;

    private StripeClient CreateStripeClient()
    {
        var key = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("StripeSecretKey is not configured.");
        return new StripeClient(key);
    }

    public async Task<StripePriceInfo> GetPriceInfoAsync(string countryName, string stripeCustomerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(countryName))
            return null;

        var client = CreateStripeClient();
        var productService = new ProductService(client);
        var productOptions = new ProductListOptions { Limit = 100 };
        Stripe.Product product = null;

        do
        {
            var products = await productService.ListAsync(productOptions, cancellationToken: ct);
            product = products.Data.FirstOrDefault(x =>
                x.Active == true &&
                string.Equals(x.Description, "Acceptance of an Service Request", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.UnitLabel, countryName, StringComparison.OrdinalIgnoreCase));

            if (product == null && products.HasMore && products.Data.Count > 0)
                productOptions.StartingAfter = products.Data[^1].Id;
            else
                break;
        } while (true);

        if (product == null)
            return null;

        var priceService = new PriceService(client);
        var prices = await priceService.ListAsync(new PriceListOptions
        {
            Product = product.Id,
            Active = true,
            Limit = 100
        }, cancellationToken: ct);
        var price = prices.Data.FirstOrDefault(x => x.Active == true);
        if (price == null || string.IsNullOrWhiteSpace(price.Currency))
            return null;

        var currency = price.Currency.ToUpperInvariant();
        var minorAmount = price.UnitAmountDecimal ?? (price.UnitAmount.HasValue ? price.UnitAmount.Value : 0m);
        var zeroDecimalCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BIF", "CLP", "DJF", "GNF", "HUF", "JPY", "KMF", "KRW",
            "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
        };

        var paymentMethods = string.IsNullOrWhiteSpace(stripeCustomerId)
            ? null
            : await new PaymentMethodService(client).ListAsync(new PaymentMethodListOptions
            {
                Customer = stripeCustomerId,
                Type = "card",
                Limit = 100
            }, cancellationToken: ct);
        var card = paymentMethods?.Data.FirstOrDefault(x => x.Card != null)?.Card;

        var symbol = CultureInfo.GetCultures(CultureTypes.AllCultures)
            .Where(x => !x.IsNeutralCulture)
            .Select(x => { try { return new RegionInfo(x.Name); } catch { return null; } })
            .Where(x => x != null && string.Equals(x.ISOCurrencySymbol, currency, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.CurrencySymbol)
            .FirstOrDefault();

        return new StripePriceInfo
        {
            Amount = zeroDecimalCurrencies.Contains(currency) ? minorAmount : minorAmount / 100m,
            Currency = symbol ?? currency,
            ProductId = product.Id,
            PriceId = price.Id,
            Brand = card?.Brand,
            Last4 = card?.Last4,
            CurrencyCode = currency,
            AmountMinor = (long)minorAmount
        };
    }

    public async Task<StripePriceInfo> GetPromotionPriceInfoAsync(string countryName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(countryName))
            return null;

        var client = CreateStripeClient();
        var productService = new ProductService(client);
        var productOptions = new ProductListOptions { Limit = 100 };
        Stripe.Product product = null;
        do
        {
            var products = await productService.ListAsync(productOptions, cancellationToken: ct);
            product = products.Data.FirstOrDefault(x =>
                x.Active == true &&
                string.Equals(x.Description, "Service Promotion", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.UnitLabel, countryName, StringComparison.OrdinalIgnoreCase));
            if (product == null && products.HasMore && products.Data.Count > 0)
                productOptions.StartingAfter = products.Data[^1].Id;
            else
                break;
        } while (true);

        if (product == null)
            return null;

        var priceService = new PriceService(client);
        var prices = await priceService.ListAsync(new PriceListOptions
        {
            Product = product.Id,
            Active = true,
            Limit = 100
        }, cancellationToken: ct);
        var price = prices.Data.Where(x => x.Active == true).OrderByDescending(x => x.Created).FirstOrDefault();
        if (price == null || string.IsNullOrWhiteSpace(price.Currency))
            return null;

        var currency = price.Currency.ToUpperInvariant();
        var amountMinor = price.UnitAmountDecimal ?? (price.UnitAmount.HasValue ? price.UnitAmount.Value : 0m);
        var zeroDecimalCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BIF", "CLP", "DJF", "GNF", "HUF", "JPY", "KMF", "KRW",
            "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
        };
        var decimals = zeroDecimalCurrencies.Contains(currency) ? 0 : 2;
        var divisor = decimals == 0 ? 1m : 100m;
        return new StripePriceInfo
        {
            Amount = amountMinor / divisor,
            Currency = currency,
            CurrencyCode = currency,
            ProductId = product.Id,
            PriceId = price.Id,
            AmountMinor = (long)amountMinor
        };
    }

    public async Task<PaymentIntent> CreateAcceptancePaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
            throw new InvalidOperationException("A Stripe customer is required for acceptance checkout.");

        var price = await GetPriceInfoAsync(countryName, stripeCustomerId, ct);
        if (price == null || price.AmountMinor <= 0 || string.IsNullOrWhiteSpace(price.CurrencyCode))
            throw new InvalidOperationException("No active Stripe acceptance price is configured for this order country.");

        var options = new PaymentIntentCreateOptions
        {
            Customer = stripeCustomerId,
            Amount = price.AmountMinor,
            Currency = price.CurrencyCode.ToLowerInvariant(),
            PaymentMethodTypes = new List<string> { "card" },
            Metadata = new Dictionary<string, string>
            {
                ["purpose"] = "service_request_acceptance",
                ["order_id"] = orderId.ToString(),
                ["provider_id"] = providerId.ToString(),
                ["country"] = countryName
            }
        };
        return await new PaymentIntentService(CreateStripeClient()).CreateAsync(options, cancellationToken: ct);
    }

    public string CreateEphemeralKey(string stripeCustomerId)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
            return string.Empty;
        var options = new EphemeralKeyCreateOptions
        {
            Customer = stripeCustomerId,
            StripeVersion = "2020-08-27"
        };
        var key = new EphemeralKeyService(CreateStripeClient()).Create(options);
        return key?.RawJObject?["secret"]?.ToString() ?? string.Empty;
    }

    public Task<string> CreateEphemeralKeyAsync(string stripeCustomerId, CancellationToken ct = default) =>
        Task.FromResult(CreateEphemeralKey(stripeCustomerId));

    public async Task<SetupIntent> CreateSetupIntentAsync(string stripeCustomerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
            throw new InvalidOperationException("A Stripe customer is required to save a payment method.");

        var options = new SetupIntentCreateOptions
        {
            Customer = stripeCustomerId,
            PaymentMethodTypes = new List<string> { "card" },
            Usage = "off_session"
        };
        return await new SetupIntentService(CreateStripeClient()).CreateAsync(options, cancellationToken: ct);
    }

    public async Task<object> CreateAndConfirmPaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, string paymentMethodId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId) || string.IsNullOrWhiteSpace(paymentMethodId))
            throw new ArgumentException("A Stripe customer and saved payment method are required.");

        var price = await GetPriceInfoAsync(countryName, stripeCustomerId, ct);
        if (price == null || price.AmountMinor <= 0 || string.IsNullOrWhiteSpace(price.CurrencyCode))
            throw new InvalidOperationException("No active Stripe acceptance price is configured for this country.");

        var options = new PaymentIntentCreateOptions
        {
            Customer = stripeCustomerId,
            Amount = price.AmountMinor,
            Currency = price.CurrencyCode.ToLowerInvariant(),
            PaymentMethod = paymentMethodId,
            Confirm = true,
            OffSession = true,
            PaymentMethodTypes = new List<string> { "card" },
            Metadata = new Dictionary<string, string>
            {
                ["purpose"] = "service_request_acceptance",
                ["provider_id"] = providerId.ToString(),
                ["order_id"] = orderId.ToString(),
                ["country"] = countryName
            }
        };
        var intent = await new PaymentIntentService(CreateStripeClient()).CreateAsync(options, cancellationToken: ct);
        return new { id = intent.Id, message = string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ? (string)null : "Payment has not completed." };
    }

    public async Task<AcceptanceVerifyResult> VerifyAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerId, Guid orderId, string countryName, CancellationToken ct = default)
    {
        var price = await GetPriceInfoAsync(countryName, stripeCustomerId, ct);
        if (price == null)
            return new AcceptanceVerifyResult { Outcome = "invalid", Message = "No Stripe acceptance price is configured for this country." };

        var service = new PaymentIntentService(CreateStripeClient());
        PaymentIntent given = null;
        if (!string.IsNullOrWhiteSpace(acceptanceId))
        {
            try { given = await service.GetAsync(acceptanceId.Trim(), cancellationToken: ct); }
            catch (StripeException) { }
        }

        if (given != null && AcceptanceBindingMatches(given, stripeCustomerId, providerId, orderId))
        {
            if (string.Equals(given.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            {
                if (AcceptanceAmountMatches(given, price))
                    return new AcceptanceVerifyResult { Outcome = "paid", PaymentIntentId = given.Id, PaymentIntentStatus = given.Status };
                return new AcceptanceVerifyResult { Outcome = "invalid", PaymentIntentStatus = given.Status, Message = "The acceptance payment amount does not match the current fee." };
            }
            return new AcceptanceVerifyResult { Outcome = "pending", PaymentIntentStatus = given.Status, Message = "Payment not completed yet." };
        }

        if (!string.IsNullOrWhiteSpace(stripeCustomerId))
        {
            var intents = await service.ListAsync(new PaymentIntentListOptions { Customer = stripeCustomerId, Limit = 100 }, cancellationToken: ct);
            var paid = intents.Data.FirstOrDefault(x =>
                string.Equals(x.Status, "succeeded", StringComparison.OrdinalIgnoreCase) &&
                AcceptanceBindingMatches(x, stripeCustomerId, providerId, orderId) &&
                AcceptanceAmountMatches(x, price));
            if (paid != null)
                return new AcceptanceVerifyResult { Outcome = "paid", PaymentIntentId = paid.Id, PaymentIntentStatus = paid.Status };
        }

        return string.IsNullOrWhiteSpace(acceptanceId)
            ? new AcceptanceVerifyResult { Outcome = "pending", Message = "Payment not completed yet." }
            : new AcceptanceVerifyResult { Outcome = "invalid", Message = "Acceptance payment not found or does not match this order." };
    }

    public async Task<AcceptanceCancelResult> CancelAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerId, Guid orderId, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        var resultStatus = "canceled";
        if (!string.IsNullOrWhiteSpace(acceptanceId))
        {
            PaymentIntent given;
            try { given = await service.GetAsync(acceptanceId.Trim(), cancellationToken: ct); }
            catch (StripeException)
            {
                return new AcceptanceCancelResult { Success = false, Status = "not_found", Message = "Acceptance payment not found." };
            }

            if (!AcceptanceBindingMatches(given, stripeCustomerId, providerId, orderId))
                return new AcceptanceCancelResult { Success = false, Status = "invalid", Message = "The acceptance payment does not match this order." };

            resultStatus = await CancelIfCancelableAsync(service, given, ct);
        }

        if (!string.IsNullOrWhiteSpace(stripeCustomerId))
        {
            try
            {
                var intents = await service.ListAsync(new PaymentIntentListOptions { Customer = stripeCustomerId, Limit = 100 }, cancellationToken: ct);
                foreach (var intent in intents.Data)
                {
                    if (string.Equals(intent.Id, acceptanceId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (AcceptanceBindingMatches(intent, stripeCustomerId, providerId, orderId))
                        await CancelIfCancelableAsync(service, intent, ct);
                }
            }
            catch (StripeException) { }
        }
        return new AcceptanceCancelResult { Success = true, Status = resultStatus };
    }

    public async Task<AcceptancePixData> CreateAcceptancePixPaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, string payerName, string payerEmail, string taxId, CancellationToken ct = default)
    {
        var price = await GetPriceInfoAsync(countryName, stripeCustomerId, ct);
        if (price == null || !string.Equals(price.CurrencyCode, "BRL", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PIX is only available for Brazil (BRL) acceptance payments.");

        var options = new PaymentIntentCreateOptions
        {
            Amount = price.AmountMinor,
            Currency = "brl",
            Customer = stripeCustomerId,
            PaymentMethodTypes = new List<string> { "pix" },
            Confirm = true,
            Metadata = new Dictionary<string, string>
            {
                ["purpose"] = "service_request_acceptance",
                ["order_id"] = orderId.ToString(),
                ["provider_id"] = providerId.ToString(),
                ["country"] = countryName,
                ["method"] = "pix",
                ["tax_id"] = taxId ?? string.Empty
            }
        };
        options.AddExtraParam("payment_method_data[type]", "pix");
        options.AddExtraParam("payment_method_data[billing_details][name]", string.IsNullOrWhiteSpace(payerName) ? "ServiceApp User" : payerName);
        if (!string.IsNullOrWhiteSpace(payerEmail))
            options.AddExtraParam("payment_method_data[billing_details][email]", payerEmail);

        var intent = await new PaymentIntentService(CreateStripeClient()).CreateAsync(options, cancellationToken: ct);
        var nextAction = intent.RawJObject?["next_action"] as JObject;
        var pixDisplay = nextAction?["pix_display_qr_code"] as JObject;
        var status = string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ? "paid" : intent.Status;
        return new AcceptancePixData
        {
            PaymentIntent = intent,
            PixCode = pixDisplay?["data"]?.ToString() ?? string.Empty,
            QrImageUrl = pixDisplay?["image_url_png"]?.ToString() ?? pixDisplay?["image_url_svg"]?.ToString(),
            ExpiresAt = pixDisplay?["expires_at"]?.Value<long?>(),
            AmountMinor = price.AmountMinor,
            Currency = price.CurrencyCode
        };
    }

    private static bool AcceptanceBindingMatches(PaymentIntent intent, string stripeCustomerId, Guid providerId, Guid orderId)
    {
        if (intent?.Metadata == null)
            return false;
        return string.Equals(intent.CustomerId, stripeCustomerId, StringComparison.OrdinalIgnoreCase)
            && intent.Metadata.TryGetValue("purpose", out var purpose) && purpose == "service_request_acceptance"
            && intent.Metadata.TryGetValue("provider_id", out var provider) && provider == providerId.ToString()
            && intent.Metadata.TryGetValue("order_id", out var order) && order == orderId.ToString();
    }

    private static bool AcceptanceAmountMatches(PaymentIntent intent, StripePriceInfo price) =>
        intent != null && price != null && intent.Amount == price.AmountMinor
        && string.Equals(intent.Currency, price.CurrencyCode, StringComparison.OrdinalIgnoreCase);

    private static async Task<string> CancelIfCancelableAsync(PaymentIntentService service, PaymentIntent intent, CancellationToken ct)
    {
        if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(intent.Status, "canceled", StringComparison.OrdinalIgnoreCase))
            return intent.Status;
        try
        {
            var canceled = await service.CancelAsync(intent.Id, cancellationToken: ct);
            return canceled?.Status ?? "canceled";
        }
        catch (StripeException)
        {
            return intent.Status;
        }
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

    public async Task<object> ConfirmPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        var intent = await service.ConfirmAsync(paymentIntentId, cancellationToken: ct);
        return new { id = intent.Id, status = intent.Status };
    }

    public async Task<bool> DeleteFirstPaymentMethodAsync(string stripeCustomerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId))
            return false;

        var service = new PaymentMethodService(CreateStripeClient());
        var list = await service.ListAsync(new PaymentMethodListOptions
        {
            Customer = stripeCustomerId,
            Type = "card",
            Limit = 100
        }, cancellationToken: ct);
        var first = list.Data.FirstOrDefault();
        if (first == null)
            return false;

        await service.DetachAsync(first.Id, cancellationToken: ct);
        return true;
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
        var request = string.IsNullOrWhiteSpace(customerId)
            ? new ClientTokenRequest()
            : new ClientTokenRequest { CustomerId = customerId };
        return await gateway.ClientToken.GenerateAsync(request);
    }

    public async Task<object> CreateTransactionAsync(BraintreePaymentRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Nonce) || request.Amount <= 0)
            throw new ArgumentException("A valid payment nonce and amount are required.");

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
            status = result.IsSuccess() ? "success" : "failed",
            transactionId = result.Target?.Id,
            message = result.Message
        };
    }

    public Task<object> GetTransactionHistoryAsync(string customerId)
    {
        if (string.IsNullOrWhiteSpace(customerId))
            throw new ArgumentException("Braintree customerId is required.", nameof(customerId));

        var gateway = CreateGateway();
        var request = new TransactionSearchRequest().CustomerId.Is(customerId);
        ResourceCollection<Transaction> collection = gateway.Transaction.Search(request);
        return Task.FromResult<object>(collection);
    }
}
