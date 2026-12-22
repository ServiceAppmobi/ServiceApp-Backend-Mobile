using Braintree;
using System.Globalization;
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
    Task<StripePriceInfo> GetPriceInfoAsync(string countryName, string stripeCustomerId, CancellationToken ct = default);
}

public interface ICheckoutRepository
{
    Task<string> GenerateClientTokenAsync(string customerId = null);
    Task<object> CreateTransactionAsync(BraintreePaymentRequest request);
    object SearchTransactions(string customerId);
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
            Last4 = card?.Last4
        };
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

    public object SearchTransactions(string customerId)
    {
        if (string.IsNullOrWhiteSpace(customerId))
            throw new ArgumentException("A Braintree customer ID is required.", nameof(customerId));

        var gateway = CreateGateway();
        var request = new TransactionSearchRequest().CustomerId.Is(customerId);
        return gateway.Transaction.Search(request);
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
