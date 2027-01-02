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
    Task<object> ConfirmPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<object> ListPaymentMethodsAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<PromotionPriceInfo> FindPromotionPriceAsync(string countryCode, CancellationToken ct = default);
    Task<Stripe.PaymentIntent> CreatePromotionPaymentIntentAsync(string stripeCustomerId, long amountMinor, string currency, string description, IDictionary<string, string> metadata, CancellationToken ct = default);
    Task<Stripe.PaymentIntent> GetPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task UpdatePaymentIntentMetadataAsync(string paymentIntentId, IDictionary<string, string> metadata, CancellationToken ct = default);
    Task<string> CreateEphemeralKeyAsync(string stripeCustomerId, CancellationToken ct = default);
}

public sealed class PromotionPriceInfo
{
    public string ProductId { get; set; }
    public string PriceId { get; set; }
    public long UnitAmountMinor { get; set; }
    public string Currency { get; set; }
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

    public PaymentRepository(IConfiguration configuration) => _configuration = configuration;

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

    // Per-country "Promote my services" catalog: products carry
    // metadata product_family=promotion + country_code (alpha-2) + unit=one_notification.
    public async Task<PromotionPriceInfo> FindPromotionPriceAsync(string countryCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(countryCode)) return null;
        var client = CreateStripeClient();

        var search = await new ProductService(client).SearchAsync(new ProductSearchOptions
        {
            Query = $"metadata['country_code']:'{countryCode.ToUpperInvariant()}' AND metadata['product_family']:'promotion'",
            Limit = 10
        }, cancellationToken: ct);

        var product = search.Data.FirstOrDefault(p =>
            p.Active == true
            && p.Metadata != null
            && p.Metadata.TryGetValue("product_family", out var pf)
            && string.Equals(pf, "promotion", StringComparison.OrdinalIgnoreCase));
        if (product == null) return null;

        var prices = await new PriceService(client).ListAsync(new PriceListOptions
        {
            Product = product.Id,
            Active = true,
            Limit = 100
        }, cancellationToken: ct);
        var eligible = prices.Data.Where(p => p.Type == "one_time" && p.UnitAmount > 0).ToList();
        var price = eligible.FirstOrDefault(p => p.Id == product.DefaultPriceId) ?? (eligible.Count == 1 ? eligible[0] : null);
        if (price == null || !price.UnitAmount.HasValue) return null;

        return new PromotionPriceInfo
        {
            ProductId = product.Id,
            PriceId = price.Id,
            UnitAmountMinor = price.UnitAmount.Value,
            Currency = (price.Currency ?? "usd").ToLowerInvariant()
        };
    }

    public async Task<Stripe.PaymentIntent> CreatePromotionPaymentIntentAsync(string stripeCustomerId, long amountMinor, string currency, string description, IDictionary<string, string> metadata, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        return await service.CreateAsync(new PaymentIntentCreateOptions
        {
            Amount = amountMinor,
            Currency = currency,
            Customer = string.IsNullOrWhiteSpace(stripeCustomerId) ? null : stripeCustomerId,
            Description = description,
            Metadata = metadata != null ? new Dictionary<string, string>(metadata) : null,
            AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true }
        }, new RequestOptions { IdempotencyKey = metadata != null && metadata.TryGetValue("promotion_id", out var campaign) ? "mobile-promotion:" + campaign : null }, ct);
    }

    public async Task<Stripe.PaymentIntent> GetPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        return await service.GetAsync(paymentIntentId, cancellationToken: ct);
    }

    public async Task UpdatePaymentIntentMetadataAsync(string paymentIntentId, IDictionary<string, string> metadata, CancellationToken ct = default)
    {
        var service = new PaymentIntentService(CreateStripeClient());
        var intent = await service.GetAsync(paymentIntentId, cancellationToken: ct);
        var merged = intent.Metadata != null
            ? new Dictionary<string, string>(intent.Metadata)
            : new Dictionary<string, string>();
        foreach (var kv in metadata) merged[kv.Key] = kv.Value;
        await service.UpdateAsync(paymentIntentId, new PaymentIntentUpdateOptions { Metadata = merged }, cancellationToken: ct);
    }

    public async Task<string> CreateEphemeralKeyAsync(string stripeCustomerId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCustomerId)) return string.Empty;
        var key = await new EphemeralKeyService(CreateStripeClient()).CreateAsync(new EphemeralKeyCreateOptions
        {
            Customer = stripeCustomerId,
            StripeVersion = "2024-06-20"
        }, cancellationToken: ct);
        return key.Secret ?? string.Empty;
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

