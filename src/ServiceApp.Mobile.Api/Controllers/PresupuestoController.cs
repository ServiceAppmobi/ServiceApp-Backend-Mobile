using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Models.AccountModel;
using RoyalApps.Areas.API.Models;
using RoyalApps.Repositories;
using Stripe;

namespace RoyalApps.Areas.API;

[ApiAuthorize(RoyalApps.Areas.api.Models.AccountModel.AccountType.ServiceProvider)]
public class PresupuestoController : ApiControllerBase
{
    private readonly IAccountRepository _accountRepository;
    private readonly IUserDetailsRepository _userDetailsRepository;
    private readonly IConfiguration _configuration;

    public PresupuestoController(
        IAccountRepository accountRepository,
        IUserDetailsRepository userDetailsRepository,
        IConfiguration configuration)
    {
        _accountRepository = accountRepository;
        _userDetailsRepository = userDetailsRepository;
        _configuration = configuration;
    }

    private StripeClient CreateStripeClient()
    {
        var key = _configuration["AppSettings:StripeSecretKey"]
            ?? _configuration["Stripe:SecretKey"]
            ?? _configuration["Stripe_Secret_Key"];
        if (string.IsNullOrWhiteSpace(key) || key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("StripeSecretKey is not configured.");
        return new StripeClient(key);
    }

    private string GetStripePublishableKey()
    {
        return _configuration["AppSettings:Stripe_Publishable_Key"]
            ?? _configuration["AppSettings:StripePublishableKey"]
            ?? _configuration["Stripe_Publishable_Key"]
            ?? _configuration["StripePublishableKey"]
            ?? string.Empty;
    }

    private static bool IsValidEmail(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        try
        {
            var parsed = new System.Net.Mail.MailAddress(value.Trim());
            return string.Equals(parsed.Address, value.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, PresupuestoPrice Price)> PresupuestoPriceCache = new();

    private sealed record PresupuestoPrice(
        long AmountMinor, string Currency, string CountryCode,
        string ProductId = null, string PriceId = null, string Source = "catalogue");

    private static string NormalizeDocumentCountry(string codeOrName)
    {
        var value = (codeOrName ?? string.Empty).Trim().ToUpperInvariant();
        return value switch
        {
            "BR" or "BRAZIL" or "BRASIL" => "BR",
            "CL" or "CHILE" => "CL",
            "CO" or "COLOMBIA" => "CO",
            "PE" or "PERU" or "PERÚ" => "PE",
            "UY" or "URUGUAY" => "UY",
            "AR" or "ARGENTINA" => "AR",
            "BO" or "BOLIVIA" => "BO",
            "EC" or "ECUADOR" => "EC",
            "GY" or "GUYANA" => "GY",
            "PY" or "PARAGUAY" => "PY",
            "SR" or "SURINAME" => "SR",
            "VE" or "VENEZUELA" => "VE",
            _ => string.Empty
        };
    }

    private static PresupuestoPrice CataloguePrice(string plan, string countryCode)
    {
        var (currency, inicio, completo) = countryCode switch
        {
            "BR" => ("BRL", 990L, 3990L),
            "CL" => ("CLP", 1990L, 7990L),
            "CO" => ("COP", 790000L, 2990000L),
            "PE" => ("PEN", 790L, 2990L),
            "UY" => ("UYU", 9900L, 39900L),
            _ => ("USD", 299L, 999L)
        };
        return new PresupuestoPrice(plan == "COMPLETO" ? completo : inicio, currency, countryCode);
    }

    private static bool IsPresupuestoProduct(Product product)
    {
        var text = ((product?.Name ?? string.Empty) + " " + (product?.Description ?? string.Empty)).ToLowerInvariant();
        return text.Contains("presupuesto") || text.Contains("orçamento") ||
            text.Contains("orcamento") || text.Contains("serviceapp docs") ||
            text.Contains("docs.serviceapp");
    }

    private static PresupuestoPrice PriceFromStripe(Price price, string plan, string countryCode, string source)
    {
        if (price == null || !price.Active || price.Recurring != null ||
            !price.UnitAmountDecimal.HasValue || price.UnitAmountDecimal.Value <= 0 ||
            string.IsNullOrWhiteSpace(price.Currency))
            return null;
        return new PresupuestoPrice(
            (long)price.UnitAmountDecimal.Value,
            price.Currency.ToUpperInvariant(),
            countryCode,
            price.ProductId,
            price.Id,
            source);
    }

    private async Task<PresupuestoPrice> ConfiguredPriceAsync(
        string plan, string countryCode, StripeClient client, CancellationToken ct)
    {
        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(countryCode))
            names.Add("Presupuesto_Price_" + plan + "_" + countryCode);
        names.Add("Presupuesto_Price_" + plan);
        names.Add("PresupuestoPrice" + (plan == "COMPLETO" ? "Completo" : "Inicio"));

        var service = new PriceService(client);
        foreach (var name in names)
        {
            var value = _configuration[name] ??
                Environment.GetEnvironmentVariable(name) ??
                Environment.GetEnvironmentVariable(name.ToUpperInvariant());
            if (string.IsNullOrWhiteSpace(value) ||
                value.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase) ||
                value.Trim().StartsWith("__", StringComparison.Ordinal) ||
                !value.Trim().StartsWith("price_", StringComparison.Ordinal))
                continue;
            try
            {
                var stripePrice = await service.GetAsync(value.Trim(), cancellationToken: ct);
                var resolved = PriceFromStripe(stripePrice, plan, countryCode, "configured_price");
                if (resolved != null) return resolved;
            }
            catch (StripeException)
            {
                // Invalid configured IDs must not block the server catalogue fallback.
            }
        }
        return null;
    }

    private async Task<PresupuestoPrice> DiscoverStripePriceAsync(
        string plan, PresupuestoPrice catalogue, StripeClient client, CancellationToken ct)
    {
        try
        {
            var products = new ProductService(client);
            var prices = new PriceService(client);
            var productOptions = new ProductListOptions { Limit = 100, Active = true };
            while (true)
            {
                var page = await products.ListAsync(productOptions, cancellationToken: ct);
                if (page.Data.Count == 0) return null;
                foreach (var product in page.Data)
                {
                    if (!IsPresupuestoProduct(product)) continue;
                    var priceOptions = new PriceListOptions
                    {
                        Product = product.Id,
                        Active = true,
                        Limit = 100
                    };
                    while (true)
                    {
                        var pricePage = await prices.ListAsync(priceOptions, cancellationToken: ct);
                        foreach (var stripePrice in pricePage.Data)
                        {
                            var resolved = PriceFromStripe(stripePrice, plan, catalogue.CountryCode, "stripe_price");
                            if (resolved != null &&
                                resolved.AmountMinor == catalogue.AmountMinor &&
                                string.Equals(resolved.Currency, catalogue.Currency, StringComparison.OrdinalIgnoreCase))
                                return resolved;
                        }
                        if (!pricePage.HasMore || pricePage.Data.Count == 0) break;
                        priceOptions.StartingAfter = pricePage.Data[^1].Id;
                    }
                }
                if (!page.HasMore || page.Data.Count == 0) return null;
                productOptions.StartingAfter = page.Data[^1].Id;
            }
        }
        catch (StripeException)
        {
            return null;
        }
    }

    private async Task<PresupuestoPrice> ResolvePriceAsync(string plan, string country, CancellationToken ct)
    {
        var code = NormalizeDocumentCountry(country);
        var cacheKey = plan + "|" + code;
        if (PresupuestoPriceCache.TryGetValue(cacheKey, out var cached) &&
            cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Price;

        var catalogue = CataloguePrice(plan, code);
        PresupuestoPrice resolved = catalogue;
        try
        {
            var client = CreateStripeClient();
            var configured = await ConfiguredPriceAsync(plan, code, client, ct);
            if (configured != null) resolved = configured;
            else resolved = await DiscoverStripePriceAsync(plan, catalogue, client, ct) ?? catalogue;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            resolved = catalogue;
        }

        PresupuestoPriceCache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(5), resolved);
        return resolved;
    }

    [HttpPost]
    [Route("/api/Presupuesto/Prices")]
    public async Task<IActionResult> GetPrices([FromBody] PresupuestoCreatePaymentIntentRequest request, CancellationToken ct)
    {
        if (request == null) return BadRequest(new { status = "invalid", message = "Request body is required." });
        var country = !string.IsNullOrWhiteSpace(request.CountryCode) ? request.CountryCode : request.Country;
        var inicio = await ResolvePriceAsync("INICIO", country, ct);
        var completo = await ResolvePriceAsync("COMPLETO", country, ct);
        return Ok(new
        {
            inicio = new { amountMinor = inicio.AmountMinor, currency = inicio.Currency, productId = inicio.ProductId, priceId = inicio.PriceId, source = inicio.Source },
            completo = new { amountMinor = completo.AmountMinor, currency = completo.Currency, productId = completo.ProductId, priceId = completo.PriceId, source = completo.Source },
            countryCode = NormalizeDocumentCountry(country)
        });
    }

    [HttpPost]
    [Route("/api/Presupuesto/CreatePaymentIntent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] PresupuestoCreatePaymentIntentRequest request, CancellationToken ct)
    {
        if (request == null)
            return BadRequest(new { status = "invalid", paid = false, message = "Request body is required." });

        var rawPlan = (!string.IsNullOrWhiteSpace(request.Plan) ? request.Plan : request.Tier)?.Trim().ToUpperInvariant();
        if (rawPlan is not ("INICIO" or "COMPLETO" or "PRO"))
            return BadRequest(new { status = "invalid", paid = false, message = "A valid plan (INICIO or COMPLETO) is required." });

        // Entitlements and pricing cannot be escalated with client-supplied DocumentCount.
        var isCompleto = rawPlan is "COMPLETO" or "PRO";
        var plan = isCompleto ? "COMPLETO" : "INICIO";
        var docCount = isCompleto ? 3 : 1;

        if (!IsValidEmail(request.CompanyEmail) || !IsValidEmail(request.ClientEmail))
            return BadRequest(new { status = "invalid_email", paid = false, message = "Valid company and client email addresses are required." });

        var selectedCountry = !string.IsNullOrWhiteSpace(request.CountryCode) ? request.CountryCode : request.Country;
        var price = await ResolvePriceAsync(plan, selectedCountry, ct);
        if (price == null)
            return BadRequest(new { status = "invalid_plan", paid = false, message = "Use INICIO (1 document) or COMPLETO (3 documents)." });
        var countryCode = price.CountryCode;
        var currency = price.Currency;
        var amountMinor = price.AmountMinor;

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var crmContactId))
            return Unauthorized(new { status = "invalid_user", paid = false, message = "A verified CRM user profile is required." });

        // Amount and currency are deliberately server-authoritative.
        // Client-supplied Amount/Currency values are ignored; the selected plan
        // and country are mapped to the configured price above.
        try
        {
            var client = CreateStripeClient();
            string customerId = null;

            var customerService = new CustomerService(client);
            var existingCustomers = await customerService.ListAsync(new CustomerListOptions
            {
                Email = request.CompanyEmail.Trim(),
                Limit = 100
            }, cancellationToken: ct);

            var ownedCustomer = existingCustomers.Data.FirstOrDefault(customer =>
                customer.Metadata != null &&
                customer.Metadata.TryGetValue("serviceapp_user_id", out var customerOwner) &&
                string.Equals(customerOwner, crmContactId.ToString(), StringComparison.OrdinalIgnoreCase));

            if (ownedCustomer != null)
            {
                customerId = ownedCustomer.Id;
            }
            else
            {
                var createdCustomer = await customerService.CreateAsync(new CustomerCreateOptions
                {
                    Email = request.CompanyEmail.Trim(),
                    Name = UserName,
                    Metadata = new Dictionary<string, string>
                    {
                        ["serviceapp_user_id"] = crmContactId.ToString(),
                        ["purpose"] = "presupuesto"
                    }
                }, cancellationToken: ct);
                customerId = createdCustomer.Id;
            }

            var intentService = new PaymentIntentService(client);
            var paymentIntent = await intentService.CreateAsync(new PaymentIntentCreateOptions
            {
                Amount = amountMinor,
                Currency = currency.ToLowerInvariant(),
                Customer = customerId,
                // Presupuesto is a one-time Stripe payment. PIX is offered only
                // for Brazilian BRL purchases; all other countries use Stripe card.
                PaymentMethodTypes = string.Equals(countryCode, "BR", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(currency, "BRL", StringComparison.OrdinalIgnoreCase)
                    ? new List<string> { "card", "pix" }
                    : new List<string> { "card" },
                Metadata = new Dictionary<string, string>
                {
                    ["purpose"] = "presupuesto",
                    ["user_id"] = details?.UserIdCrm ?? UserId,
                    ["plan"] = plan,
                    ["document_count"] = docCount.ToString(),
                    ["country_code"] = countryCode,
                    ["amount_minor"] = amountMinor.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["currency"] = currency,
                    ["price_source"] = price.Source,
                    ["company_email"] = request.CompanyEmail ?? string.Empty,
                    ["client_email"] = request.ClientEmail ?? string.Empty,
                    ["document_number"] = !string.IsNullOrWhiteSpace(request.DocumentNumber) ? request.DocumentNumber : request.DocNumber ?? string.Empty,
                    ["product_id"] = price.ProductId ?? string.Empty,
                    ["price_id"] = price.PriceId ?? string.Empty
                }
            }, cancellationToken: ct);

            var ephemeralKeySecret = string.Empty;
            try
            {
                var ephemeralService = new EphemeralKeyService(client);
                var ephemeralKey = await ephemeralService.CreateAsync(new EphemeralKeyCreateOptions
                {
                    Customer = customerId,
                    StripeVersion = "2024-06-20"
                }, cancellationToken: ct);
                ephemeralKeySecret = ephemeralKey.Secret ?? string.Empty;
            }
            catch
            {
                ephemeralKeySecret = string.Empty;
            }

            return Ok(new
            {
                status = "pending_payment",
                paid = false,
                clientSecret = paymentIntent.ClientSecret,
                paymentIntentId = paymentIntent.Id,
                customerId,
                ephemeralKeySecret,
                customer = new { id = customerId, ephemeralKeySecret },
                publishableKey = GetStripePublishableKey(),
                amountMinor,
                amountCents = amountMinor,
                currency,
                productId = price.ProductId,
                priceId = price.PriceId,
                priceSource = price.Source,
                plan,
                documentCount = docCount,
                countryCode
            });
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.BadGateway, new { status = "error", paid = false, message = ex.Message });
        }
    }

    [HttpPost]
    [Route("/api/Presupuesto/ConfirmPayment")]
    public async Task<IActionResult> ConfirmPayment([FromBody] PresupuestoConfirmPaymentRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PaymentIntentId))
            return BadRequest(new { status = "invalid", paid = false, message = "paymentIntentId is required." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var ownerContactId))
            return Unauthorized(new { status = "invalid_user", paid = false, message = "A verified CRM user profile is required." });

        var client = CreateStripeClient();
        var intentService = new PaymentIntentService(client);
        var intent = await intentService.GetAsync(request.PaymentIntentId, cancellationToken: ct);

        if (!intent.Metadata.TryGetValue("purpose", out var purpose) ||
            !string.Equals(purpose, "presupuesto", StringComparison.OrdinalIgnoreCase) ||
            !intent.Metadata.TryGetValue("user_id", out var paymentOwner) ||
            !string.Equals(paymentOwner, ownerContactId.ToString(), StringComparison.OrdinalIgnoreCase))
            return NotFound(new { status = "not_found", paid = false, message = "PaymentIntent was not found for this account." });

        if (!intent.Metadata.TryGetValue("plan", out var paidPlan) ||
            !intent.Metadata.TryGetValue("document_count", out var paidDocumentCount) ||
            !int.TryParse(paidDocumentCount, out var entitlementCount) ||
            entitlementCount != (string.Equals(paidPlan, "COMPLETO", StringComparison.OrdinalIgnoreCase) ? 3 : 1))
            return StatusCode(409, new { status = "invalid_entitlement", paid = false, message = "Payment entitlement metadata is invalid." });

        if (!string.IsNullOrWhiteSpace(request.Plan) &&
            !string.Equals(request.Plan, paidPlan, StringComparison.OrdinalIgnoreCase))
            return Conflict(new { status = "plan_mismatch", paid = false, message = "The requested plan does not match the paid plan." });

        if (request.DocumentCount.HasValue && request.DocumentCount.Value != entitlementCount)
            return Conflict(new { status = "document_count_mismatch", paid = false, message = "The document count does not match the paid entitlement." });

        if (!intent.Metadata.TryGetValue("amount_minor", out var amountText) ||
            !long.TryParse(amountText, out var expectedAmount) || expectedAmount <= 0 ||
            !intent.Metadata.TryGetValue("currency", out var expectedCurrency) ||
            string.IsNullOrWhiteSpace(expectedCurrency) ||
            !string.Equals(intent.Currency, expectedCurrency, StringComparison.OrdinalIgnoreCase) ||
            (intent.Status == "succeeded" && intent.AmountReceived > 0 ? intent.AmountReceived : intent.Amount) != expectedAmount)
            return Conflict(new { status = "payment_amount_mismatch", paid = false, message = "Stripe amount or currency does not match the server-created payment." });

        if (!intent.Metadata.TryGetValue("price_source", out var priceSource) ||
            (priceSource != "catalogue" &&
             (!intent.Metadata.TryGetValue("price_id", out var configuredPriceId) || string.IsNullOrWhiteSpace(configuredPriceId))))
            return Conflict(new { status = "invalid_price_binding", paid = false, message = "The server price binding is incomplete." });

        if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new
            {
                status = "paid",
                paid = true,
                paymentIntentId = intent.Id,
                transactionId = intent.Id,
                amountMinor = intent.AmountReceived > 0 ? intent.AmountReceived : intent.Amount,
                currency = intent.Currency?.ToUpperInvariant(),
                plan = paidPlan,
                documentCount = entitlementCount,
                countryCode = intent.Metadata.TryGetValue("country_code", out var paidCountry) ? paidCountry : null
            });
        }

        return StatusCode(402, new
        {
            status = intent.Status ?? "pending_payment",
            paid = false,
            paymentIntentId = intent.Id
        });
    }

    [HttpPost]
    [Route("/api/Presupuesto/CancelPayment")]
    public async Task<IActionResult> CancelPayment([FromBody] PresupuestoConfirmPaymentRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PaymentIntentId))
            return BadRequest(new { status = "invalid", message = "paymentIntentId is required." });

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var ownerContactId))
            return Unauthorized(new { status = "invalid_user", message = "A verified CRM user profile is required." });

        var client = CreateStripeClient();
        var intentService = new PaymentIntentService(client);
        var intent = await intentService.GetAsync(request.PaymentIntentId, cancellationToken: ct);
        if (!intent.Metadata.TryGetValue("purpose", out var purpose) ||
            !string.Equals(purpose, "presupuesto", StringComparison.OrdinalIgnoreCase) ||
            !intent.Metadata.TryGetValue("user_id", out var paymentOwner) ||
            !string.Equals(paymentOwner, ownerContactId.ToString(), StringComparison.OrdinalIgnoreCase))
            return NotFound(new { status = "not_found", message = "PaymentIntent was not found for this account." });

        if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
            return Conflict(new { status = "already_paid", cancelled = false, paymentIntentId = intent.Id });

        if (!string.Equals(intent.Status, "canceled", StringComparison.OrdinalIgnoreCase))
            await intentService.CancelAsync(intent.Id, cancellationToken: ct);

        return Ok(new { cancelled = true, paymentIntentId = intent.Id, status = "canceled" });
    }
}
