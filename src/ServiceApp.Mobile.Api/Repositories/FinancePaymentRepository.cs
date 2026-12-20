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
    Task<object> CreatePromotionPaymentIntentAsync(string stripeCustomerId, Guid providerContactId, SendServicePromotionRequest request, CancellationToken ct = default, string idempotencyKey = null);
    PromotionPriceInfo GetPromotionPriceInfo(Guid providerContactId);
    Task<Stripe.PaymentIntent> GetPromotionPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<Stripe.PaymentIntent> CancelPromotionPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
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
