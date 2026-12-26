using System.Globalization;
using System.Text;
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
    FinancesModel GetFinances(Guid contactId);
    RentBalanceModel GetRentBalance(Guid contactId);
    List<RentModel> GetRents(Guid contactId);
    List<RentPaidModel> GetPaidRents(Guid contactId);
}

public interface IPaymentRepository
{
    Task<object> CreatePaymentIntentAsync(string stripeCustomerId, BeginPaymentRequest request, CancellationToken ct = default);
    Task<object> ConfirmPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<object> ListPaymentMethodsAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<bool> DeleteFirstPaymentMethodAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<StripePriceInfo> GetPriceInfoAsync(string countryName, string stripeCustomerId, CancellationToken ct = default);
    Task<StripePriceInfo> GetPromotionPriceInfoAsync(string countryName, CancellationToken ct = default);
    Task<PaymentIntent> CreatePromotionPaymentIntentAsync(string customerId, Guid providerId, string campaignId, Guid serviceId, int recipientCount, double radiusKm, long amountMinor, string currency, string priceId, DateTime validUntil, string idempotencyKey, string description = null, CancellationToken ct = default);
    Task<PaymentIntent> CreatePromotionPixPaymentIntentAsync(string customerId, Guid providerId, string campaignId, Guid serviceId, int recipientCount, double radiusKm, long amountMinor, string currency, string priceId, DateTime validUntil, string payerName, string payerEmail, string taxId, string idempotencyKey, string description = null, CancellationToken ct = default);
    Task<List<PaymentIntent>> ListPromotionPaymentIntentsAsync(string customerId, string campaignId, CancellationToken ct = default);
    Task<PaymentIntent> GetPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<PaymentIntent> UpdatePaymentIntentMetadataAsync(string paymentIntentId, Dictionary<string, string> metadata, CancellationToken ct = default);
    Task<PaymentIntent> CancelPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default);
    Task<PaymentIntent> CreateAcceptancePaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, CancellationToken ct = default);
    Task<string> CreateEphemeralKeyAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<SetupIntent> CreateSetupIntentAsync(string stripeCustomerId, CancellationToken ct = default);
    Task<object> CreateAndConfirmPaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, string paymentMethodId, CancellationToken ct = default);
    Task<AcceptanceVerifyResult> VerifyAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerId, Guid orderId, string countryName, CancellationToken ct = default);
    Task<AcceptanceCancelResult> CancelAcceptancePaymentAsync(string acceptanceId, string stripeCustomerId, Guid providerId, Guid orderId, CancellationToken ct = default);
    Task<AcceptancePixData> CreateAcceptancePixPaymentIntentAsync(string stripeCustomerId, Guid providerId, Guid orderId, string countryName, string payerName, string payerEmail, string taxId, CancellationToken ct = default);
}

public class FinanceRepository : IFinanceRepository
{
    private readonly ICrmClientFactory _crmFactory;
    private readonly IConfiguration _configuration;

    public FinanceRepository(ICrmClientFactory crmFactory, IConfiguration configuration)
    {
        _crmFactory = crmFactory;
        _configuration = configuration;
    }

    private sealed class FinancesData
    {
        public Entity Apartment { get; set; }
        public decimal BalanceAmount { get; set; }
        public string Country { get; set; }
        public string CountryCode { get; set; }
        public string Currency { get; set; }
        public string CurrencySymbol { get; set; }
        public List<Entity> AdvancePayments { get; set; } = new();
        public List<Entity> Payments { get; set; } = new();
    }

    private string FallbackCurrency =>
        _configuration["Currency"] ?? _configuration["AppSettings:Currency"] ?? "EUR";

    private static object Attr(Entity e, string name)
    {
        if (e == null) return null;
        foreach (var pair in e.Attributes)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        return null;
    }

    private static T Attr<T>(Entity e, string name)
    {
        var value = Attr(e, name);
        if (value is T typed) return typed;
        if (value is OptionSetValue osv && typeof(T) == typeof(int)) return (T)(object)osv.Value;
        if (value is Money money && typeof(T) == typeof(decimal)) return (T)(object)money.Value;
        return default;
    }

    private static EntityReference Ref(Entity e, string name) => Attr(e, name) as EntityReference;

    private static string Text(Entity e, params string[] names)
    {
        foreach (var name in names)
        {
            var value = Attr(e, name);
            if (value is string s && !string.IsNullOrWhiteSpace(s)) return s;
            if (value is Money m) return m.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static decimal? DecimalAttr(Entity e, params string[] names)
    {
        foreach (var name in names)
        {
            var value = Attr(e, name);
            if (value is Money m) return m.Value;
            if (value is decimal d) return d;
            if (value is double db) return (decimal)db;
        }
        return null;
    }

    private static DateTime CreatedOn(Entity e)
        => Attr(e, "createdon") is DateTime dt ? dt : DateTime.MinValue;

    private static DateTime? DateAttr(Entity e, params string[] names)
    {
        foreach (var name in names)
        {
            var value = Attr(e, name);
            if (value is DateTime dt) return dt;
        }
        return null;
    }

    private static int? IntAttr(Entity e, params string[] names)
    {
        foreach (var name in names)
        {
            var value = Attr(e, name);
            if (value is OptionSetValue osv) return osv.Value;
            if (value is int i) return i;
        }
        return null;
    }

    private static string FormattedAttr(Entity e, string name)
    {
        if (e?.FormattedValues == null) return null;
        foreach (var pair in e.FormattedValues)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        return null;
    }

    /// <summary>
    /// The logged user's apartment, derived server-side from the CRM
    /// contact only - never from a client-supplied apartment id.
    /// Primary relation: contact.new_lokal. Fallback: an apartment
    /// (new_lokal) naming the contact as tenant/owner.
    /// </summary>
    private static Entity ResolveApartment(IOrganizationService service, Entity contact)
    {
        if (contact == null) return null;
        var direct = Ref(contact, "new_lokal");
        if (direct != null)
        {
            try
            {
                return service.Retrieve("new_lokal", direct.Id, new ColumnSet(true));
            }
            catch { /* fall through to relation scan */ }
        }
        var contactId = contact.Id;
        var query = new QueryExpression("new_lokal")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression(LogicalOperator.Or),
            TopCount = 1
        };
        query.Criteria.AddCondition("new_najemca1", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_wasciciel", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_wlasciciel2", ConditionOperator.Equal, contactId);
        query.Criteria.AddCondition("new_wasciciel3", ConditionOperator.Equal, contactId);
        query.AddOrder("new_name", OrderType.Ascending);
        return service.RetrieveMultiple(query).Entities.FirstOrDefault();
    }

    private static void ResolveCountry(IOrganizationService service, Entity contact, FinancesData result)
    {
        try
        {
            var candidates = new List<KeyValuePair<string, string>>();
            var apartment = result.Apartment;
            if (apartment != null)
            {
                AddCountryCandidate(service, candidates, Ref(apartment, "new_pastwo"));
                var communityRef = Ref(apartment, "new_wsplnota") ?? Ref(apartment, "new_wspolnota");
                if (communityRef != null)
                {
                    var account = service.Retrieve("account", communityRef.Id,
                        new ColumnSet("new_pastwo", "address1_country"));
                    AddCountryCandidate(service, candidates, Ref(account, "new_pastwo"));
                    var accountCountry = Text(account, "address1_country");
                    if (!string.IsNullOrWhiteSpace(accountCountry))
                        candidates.Add(new KeyValuePair<string, string>(accountCountry, accountCountry));
                }
            }
            AddCountryCandidate(service, candidates, Ref(contact, "new_kraj"));
            var contactCountry = Text(contact, "address1_country");
            if (!string.IsNullOrWhiteSpace(contactCountry))
                candidates.Add(new KeyValuePair<string, string>(contactCountry, contactCountry));

            foreach (var candidate in candidates)
            {
                if (result.Country == null) result.Country = candidate.Value;
                if (CountryCurrency.TryResolve(candidate.Key, out var code, out var currency, out var symbol))
                {
                    result.Country = candidate.Value;
                    result.CountryCode = code;
                    result.Currency = currency;
                    result.CurrencySymbol = symbol;
                    return;
                }
            }
        }
        catch { /* country/currency are additive; keep balance/payments */ }
    }

    private static void AddCountryCandidate(IOrganizationService service,
        List<KeyValuePair<string, string>> candidates, EntityReference countryRef)
    {
        if (countryRef == null) return;
        string name = null;
        string codeValue = null;
        try
        {
            var country = service.Retrieve("new_panstwo", countryRef.Id,
                new ColumnSet("new_name", "new_kodpanstwa"));
            name = Text(country, "new_name") ?? countryRef.Name;
            codeValue = Text(country, "new_kodpanstwa");
        }
        catch
        {
            name = countryRef.Name;
        }
        if (!string.IsNullOrWhiteSpace(codeValue))
            candidates.Add(new KeyValuePair<string, string>(codeValue,
                string.IsNullOrWhiteSpace(name) ? codeValue : name));
        if (!string.IsNullOrWhiteSpace(name))
            candidates.Add(new KeyValuePair<string, string>(name, name));
    }

    private static List<Entity> AdvancesForApartment(IOrganizationService service, Guid apartmentId)
    {
        var query = new QueryExpression("new_czynsz")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_lokal1", ConditionOperator.Equal, apartmentId) }
            }
        };
        query.AddOrder("createdon", OrderType.Descending);
        return service.RetrieveMultiple(query).Entities.ToList();
    }

    private static List<Entity> PaymentsForApartment(IOrganizationService service, Guid apartmentId)
    {
        var query = new QueryExpression("new_wplatyzaliczkiczynszowej")
        {
            ColumnSet = new ColumnSet(true),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("new_lokal", ConditionOperator.Equal, apartmentId) }
            }
        };
        query.AddOrder("createdon", OrderType.Descending);
        var payments = service.RetrieveMultiple(query).Entities.ToList();
        return payments
            .OrderByDescending(x => DateAttr(x, "new_datauregulowania") ?? CreatedOn(x))
            .ToList();
    }

    private FinancesData Finances(Guid contactId)
    {
        var service = _crmFactory.CreateOrganizationService();
        var result = new FinancesData();
        var contact = service.Retrieve("contact", contactId,
            new ColumnSet("contactid", "new_lokal", "new_saldo", "new_kraj", "address1_country"));
        if (contact == null) return result;

        result.Apartment = ResolveApartment(service, contact);
        var apartmentSaldo = result.Apartment != null ? DecimalAttr(result.Apartment, "new_saldo") : null;
        var contactSaldo = DecimalAttr(contact, "new_saldo");
        result.BalanceAmount = -(apartmentSaldo ?? contactSaldo ?? 0m);
        ResolveCountry(service, contact, result);
        if (result.Apartment == null) return result;

        result.AdvancePayments = AdvancesForApartment(service, result.Apartment.Id);
        result.Payments = PaymentsForApartment(service, result.Apartment.Id);
        return result;
    }

    private string CurrencyOf(FinancesData finances) =>
        !string.IsNullOrWhiteSpace(finances?.Currency) ? finances.Currency : FallbackCurrency;

    private static int GetRentPaymentDays(int paymentDays) => paymentDays switch
    {
        100000000 => 2,
        100000001 => 5,
        100000002 => 7,
        100000003 => 10,
        100000004 => 14,
        100000005 => 21,
        100000006 => 25,
        100000007 => 30,
        _ => 0
    };

    private static string GetPaymentType(int paymentTypeId) => paymentTypeId switch
    {
        100000000 => "Portal",
        100000001 => "Przelew bankowy",
        100000002 => "Gotówka",
        _ => string.Empty
    };

    private static string AdvanceStatusLabel(int? status)
    {
        if (!status.HasValue) return null;
        return status.Value switch
        {
            100000000 => "Do zapłaty",
            100000001 => "Niezapłacone",
            100000002 => "Nadpłata",
            100000003 => "Niedopłata",
            100000004 => "Zapłacone",
            _ => null
        };
    }

    private AdvancePaymentModel MapAdvance(Entity instalment, string currency) => new()
    {
        Id = instalment.Id.ToString(),
        StatusCode = IntAttr(instalment, "new_statusrachunku"),
        Amount = DecimalAttr(instalment, "new_sumalaczna") ?? DecimalAttr(instalment, "new_kwotarachunku"),
        Currency = currency,
        PaymentDate = DateAttr(instalment, "new_datauregulowanianaleznosci"),
        IssuedDate = CreatedOn(instalment),
        DueDate = null,
        PaymentDays = GetRentPaymentDays(IntAttr(instalment, "new_terminplatnosci") ?? 0),
        Status = FormattedAttr(instalment, "new_statusrachunku") ?? AdvanceStatusLabel(IntAttr(instalment, "new_statusrachunku"))
    };

    private ApartmentPaymentModel MapPayment(Entity payment, string currency, IDictionary<Guid, string> payerNames)
    {
        var payerRef = Ref(payment, "new_nazwisko") ?? Ref(payment, "new_kontakt");
        return new ApartmentPaymentModel
        {
            Amount = DecimalAttr(payment, "new_kwotawplaty"),
            Currency = currency,
            Date = DateAttr(payment, "new_datauregulowania") ?? CreatedOn(payment),
            PayerName = payerRef != null && payerNames.TryGetValue(payerRef.Id, out var payer) ? payer : string.Empty,
            PaymentType = GetPaymentType(IntAttr(payment, "new_typlplatnosci") ?? 0)
        };
    }

    private IDictionary<Guid, string> ResolvePayerNames(IOrganizationService service, IEnumerable<Entity> payments)
    {
        var ids = payments
            .Select(p => Ref(p, "new_nazwisko") ?? Ref(p, "new_kontakt"))
            .Where(r => r != null).Select(r => r.Id).Distinct().ToArray();
        var names = new Dictionary<Guid, string>();
        if (ids.Length == 0) return names;
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("contactid", "firstname", "lastname"),
            Criteria = new FilterExpression
            {
                Conditions = { new ConditionExpression("contactid", ConditionOperator.In, ids.Cast<object>().ToArray()) }
            }
        };
        foreach (var c in service.RetrieveMultiple(query).Entities)
        {
            var name = $"{Text(c, "firstname")} {Text(c, "lastname")}".Trim();
            if (!string.IsNullOrEmpty(name)) names[c.Id] = name;
        }
        return names;
    }

    public FinancesModel GetFinances(Guid contactId)
    {
        var data = Finances(contactId);
        var currency = CurrencyOf(data);
        var service = _crmFactory.CreateOrganizationService();
        var payerNames = ResolvePayerNames(service, data.Payments);
        var lastAdvance = data.AdvancePayments.FirstOrDefault();

        return new FinancesModel
        {
            ApartmentId = data.Apartment?.Id.ToString(),
            ApartmentName = Text(data.Apartment, "new_name"),
            BalanceAmount = data.BalanceAmount,
            Currency = currency,
            Country = data.Country,
            CountryCode = data.CountryCode,
            CurrencySymbol = data.CurrencySymbol,
            Balance = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:N2} {1}", data.BalanceAmount, currency),
            LastRent = lastAdvance != null ? new RentHeader
            {
                CreateDate = CreatedOn(lastAdvance),
                Amount = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:N2} {1}",
                    DecimalAttr(lastAdvance, "new_sumalaczna") ?? DecimalAttr(lastAdvance, "new_kwotarachunku") ?? 0m, currency),
                PaymentDate = DateAttr(lastAdvance, "new_datauregulowanianaleznosci")
            } : null,
            AdvancePayments = data.AdvancePayments.Select(x => MapAdvance(x, currency)).ToList(),
            Payments = data.Payments.Select(x => MapPayment(x, currency, payerNames)).ToList()
        };
    }

    public RentBalanceModel GetRentBalance(Guid contactId)
    {
        var data = Finances(contactId);
        var currency = CurrencyOf(data);
        var lastAdvance = data.AdvancePayments.FirstOrDefault();
        return new RentBalanceModel
        {
            Balance = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:N2} {1}", data.BalanceAmount, currency),
            BalanceAmount = data.BalanceAmount,
            Currency = currency,
            Country = data.Country,
            CountryCode = data.CountryCode,
            CurrencySymbol = data.CurrencySymbol,
            ApartmentId = data.Apartment?.Id.ToString(),
            ApartmentName = Text(data.Apartment, "new_name"),
            LastRent = lastAdvance != null ? new RentHeader
            {
                CreateDate = CreatedOn(lastAdvance),
                Amount = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:N2} {1}",
                    DecimalAttr(lastAdvance, "new_sumalaczna") ?? DecimalAttr(lastAdvance, "new_kwotarachunku") ?? 0m, currency),
                PaymentDate = DateAttr(lastAdvance, "new_datauregulowanianaleznosci")
            } : null
        };
    }

    public List<RentModel> GetRents(Guid contactId)
    {
        var data = Finances(contactId);
        var currency = CurrencyOf(data);
        return data.AdvancePayments.Select(installment =>
        {
            var advance = MapAdvance(installment, currency);
            return new RentModel
            {
                Amount = advance.Amount,
                CreateDate = CreatedOn(installment),
                Status = advance.Status,
                PaymentDays = advance.PaymentDays,
                Currency = currency,
                PaymentDate = advance.PaymentDate,
                IssuedDate = advance.IssuedDate,
                DueDate = advance.DueDate
            };
        }).ToList();
    }

    public List<RentPaidModel> GetPaidRents(Guid contactId)
    {
        var data = Finances(contactId);
        var currency = CurrencyOf(data);
        var service = _crmFactory.CreateOrganizationService();
        var payerNames = ResolvePayerNames(service, data.Payments);
        var apartmentName = Text(data.Apartment, "new_name") ?? string.Empty;
        return data.Payments.Select(payment =>
        {
            var mapped = MapPayment(payment, currency, payerNames);
            return new RentPaidModel
            {
                Amount = DecimalAttr(payment, "new_kwotawplaty"),
                CreateDate = CreatedOn(payment),
                Name = mapped.PayerName,
                Local = apartmentName,
                PaymentType = mapped.PaymentType,
                Currency = currency,
                Date = mapped.Date,
                PayerName = mapped.PayerName
            };
        }).ToList();
    }
}

public class PaymentRepository : IPaymentRepository
{
    private readonly IConfiguration _configuration;

    public PaymentRepository(IConfiguration configuration) => _configuration = configuration;

    private StripeClient CreateStripeClient()
    {
        var key = _configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"] ?? _configuration["StripeSecretKey"];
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

    private static string NormalizeCountryName(string value)
    {
        var normalized = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        var chars = normalized
            .Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            .ToArray();
        return new string(chars).Trim().ToLowerInvariant();
    }

    public static bool IsPromotionProductForCountry(Stripe.Product product, string countryName)
    {
        if (product?.Active != true || string.IsNullOrWhiteSpace(countryName))
            return false;

        // Preserve the newer generic catalog convention when it is present.
        if (string.Equals(product.Description, "Service Promotion", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(product.UnitLabel, countryName, StringComparison.OrdinalIgnoreCase))
            return true;

        var country = NormalizeCountryName(countryName);
        var countryAliases = country.Contains("brazil", StringComparison.Ordinal) ||
                             country.Contains("brasil", StringComparison.Ordinal) ? new[] { "brazil" } :
                             country.Contains("poland", StringComparison.Ordinal) ||
                             country.Contains("polska", StringComparison.Ordinal) ? new[] { "polska" } :
                             country.Contains("mexico", StringComparison.Ordinal) ? new[] { "mexico" } :
                             country.Contains("united states", StringComparison.Ordinal) ||
                             country == "usa" || country == "us" ? new[] { "usa" } :
                             country.Contains("canada", StringComparison.Ordinal) ? new[] { "canada" } :
                             new[] { country };

        var productName = NormalizeCountryName(product.Name);
        var isPromotion = productName.Contains("service promotion", StringComparison.Ordinal) ||
                          productName.Contains("promoc", StringComparison.Ordinal) ||
                          productName.Contains("divulgue", StringComparison.Ordinal);
        return isPromotion && countryAliases.Any(alias =>
            !string.IsNullOrWhiteSpace(alias) &&
            productName.StartsWith(alias + " -", StringComparison.Ordinal));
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
            product = products.Data.FirstOrDefault(x => IsPromotionProductForCountry(x, countryName));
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
        // Promotion checkout is a one-off charge; never select a recurring subscription price.
        var price = prices.Data
            .Where(x => x.Active == true && x.Recurring == null &&
                        string.Equals(x.TaxBehavior, "inclusive", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Created)
            .FirstOrDefault();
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

    public async Task<PaymentIntent> CreatePromotionPaymentIntentAsync(
        string customerId, Guid providerId, string campaignId, Guid serviceId, int recipientCount,
        double radiusKm, long amountMinor, string currency, string priceId, DateTime validUntil,
        string idempotencyKey, string description = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(customerId) || string.IsNullOrWhiteSpace(campaignId) ||
            providerId == Guid.Empty || serviceId == Guid.Empty || amountMinor <= 0 ||
            string.IsNullOrWhiteSpace(currency) || string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("Promotion checkout details are incomplete.");

        var metadata = new Dictionary<string, string>
        {
            ["purpose"] = "service_promotion",
            ["campaign_id"] = campaignId,
            ["method"] = "card",
            ["provider_id"] = providerId.ToString(),
            ["service_id"] = serviceId.ToString(),
            ["recipient_count"] = recipientCount.ToString(CultureInfo.InvariantCulture),
            ["radius_km"] = radiusKm.ToString(CultureInfo.InvariantCulture),
            ["price_id"] = priceId ?? string.Empty,
            ["description"] = description ?? string.Empty,
            ["valid_until"] = validUntil.ToString("O", CultureInfo.InvariantCulture),
            ["promotion_dispatch_status"] = "pending"
        };
        var options = new PaymentIntentCreateOptions
        {
            Customer = customerId,
            Amount = amountMinor,
            Currency = currency.ToLowerInvariant(),
            PaymentMethodTypes = new List<string> { "card" },
            Metadata = metadata
        };
        return await new PaymentIntentService(CreateStripeClient()).CreateAsync(
            options, new RequestOptions { IdempotencyKey = idempotencyKey }, cancellationToken: ct);
    }

    public async Task<PaymentIntent> CreatePromotionPixPaymentIntentAsync(
        string customerId, Guid providerId, string campaignId, Guid serviceId, int recipientCount,
        double radiusKm, long amountMinor, string currency, string priceId, DateTime validUntil,
        string payerName, string payerEmail, string taxId, string idempotencyKey, string description = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(customerId) || string.IsNullOrWhiteSpace(campaignId) ||
            providerId == Guid.Empty || serviceId == Guid.Empty || amountMinor <= 0 ||
            !string.Equals(currency, "BRL", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Promotion PIX is only available for a valid BRL campaign.");

        var metadata = new Dictionary<string, string>
        {
            ["purpose"] = "service_promotion",
            ["campaign_id"] = campaignId,
            ["provider_id"] = providerId.ToString(),
            ["service_id"] = serviceId.ToString(),
            ["recipient_count"] = recipientCount.ToString(CultureInfo.InvariantCulture),
            ["radius_km"] = radiusKm.ToString(CultureInfo.InvariantCulture),
            ["price_id"] = priceId ?? string.Empty,
            ["description"] = description ?? string.Empty,
            ["valid_until"] = validUntil.ToString("O", CultureInfo.InvariantCulture),
            ["promotion_dispatch_status"] = "pending",
            ["method"] = "pix",
            ["tax_id"] = taxId ?? string.Empty
        };
        var options = new PaymentIntentCreateOptions
        {
            Customer = customerId,
            Amount = amountMinor,
            Currency = "brl",
            PaymentMethodTypes = new List<string> { "pix" },
            Confirm = true,
            Metadata = metadata
        };
        options.AddExtraParam("payment_method_data[type]", "pix");
        options.AddExtraParam("payment_method_data[billing_details][name]", string.IsNullOrWhiteSpace(payerName) ? "ServiceApp User" : payerName);
        if (!string.IsNullOrWhiteSpace(payerEmail))
            options.AddExtraParam("payment_method_data[billing_details][email]", payerEmail);

        return await new PaymentIntentService(CreateStripeClient()).CreateAsync(options,
            new RequestOptions { IdempotencyKey = idempotencyKey }, cancellationToken: ct);
    }

    public async Task<List<PaymentIntent>> ListPromotionPaymentIntentsAsync(string customerId, string campaignId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(customerId) || string.IsNullOrWhiteSpace(campaignId))
            return new List<PaymentIntent>();
        var service = new PaymentIntentService(CreateStripeClient());
        var intents = await service.ListAsync(new PaymentIntentListOptions { Customer = customerId, Limit = 100 }, cancellationToken: ct);
        return intents.Data.Where(x => x.Metadata != null &&
            x.Metadata.TryGetValue("purpose", out var purpose) && purpose == "service_promotion" &&
            x.Metadata.TryGetValue("campaign_id", out var id) && id == campaignId).ToList();
    }

    public async Task<PaymentIntent> GetPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            throw new ArgumentException("PaymentIntent ID is required.", nameof(paymentIntentId));
        return await new PaymentIntentService(CreateStripeClient()).GetAsync(paymentIntentId, cancellationToken: ct);
    }

    public async Task<PaymentIntent> UpdatePaymentIntentMetadataAsync(string paymentIntentId, Dictionary<string, string> metadata, CancellationToken ct = default)
    {
        return await new PaymentIntentService(CreateStripeClient()).UpdateAsync(paymentIntentId,
            new PaymentIntentUpdateOptions { Metadata = metadata }, cancellationToken: ct);
    }

    public async Task<PaymentIntent> CancelPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        return await new PaymentIntentService(CreateStripeClient()).CancelAsync(paymentIntentId, cancellationToken: ct);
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
