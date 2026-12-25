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

    private sealed record PresupuestoPrice(long AmountMinor, string Currency, string CountryCode);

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

    private static PresupuestoPrice ResolvePrice(string plan, string country)
    {
        var normalizedPlan = (plan ?? string.Empty).Trim().ToUpperInvariant();
        var count = normalizedPlan is "COMPLETO" or "COMPLETE" or "PRO" ? 3 :
            normalizedPlan is "INICIO" or "START" or "BASIC" ? 1 : 0;
        if (count == 0) return null;
        var code = NormalizeDocumentCountry(country);
        var (currency, inicio, completo) = code switch
        {
            "BR" => ("BRL", 1490L, 4990L),
            "CL" => ("CLP", 1990L, 7990L),
            "CO" => ("COP", 790000L, 2990000L),
            "PE" => ("PEN", 790L, 2990L),
            "UY" => ("UYU", 9900L, 39900L),
            _ => ("USD", 299L, 999L)
        };
        return new PresupuestoPrice(count == 1 ? inicio : completo, currency, code);
    }

    [HttpPost]
    [Route("/api/Presupuesto/Prices")]
    public IActionResult GetPrices([FromBody] PresupuestoCreatePaymentIntentRequest request)
    {
        if (request == null) return BadRequest(new { status = "invalid", message = "Request body is required." });
        var country = !string.IsNullOrWhiteSpace(request.CountryCode) ? request.CountryCode : request.Country;
        var inicio = ResolvePrice("INICIO", country);
        var completo = ResolvePrice("COMPLETO", country);
        return Ok(new
        {
            inicio = new { amountMinor = inicio.AmountMinor, currency = inicio.Currency },
            completo = new { amountMinor = completo.AmountMinor, currency = completo.Currency },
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
        var price = ResolvePrice(plan, selectedCountry);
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
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true },
                Metadata = new Dictionary<string, string>
                {
                    ["purpose"] = "presupuesto",
                    ["user_id"] = details?.UserIdCrm ?? UserId,
                    ["plan"] = plan,
                    ["document_count"] = docCount.ToString(),
                    ["country_code"] = countryCode,
                    ["amount_minor"] = amountMinor.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["currency"] = currency,
                    ["price_source"] = "server_catalogue",
                    ["company_email"] = request.CompanyEmail ?? string.Empty,
                    ["client_email"] = request.ClientEmail ?? string.Empty,
                    ["document_number"] = !string.IsNullOrWhiteSpace(request.DocumentNumber) ? request.DocumentNumber : request.DocNumber ?? string.Empty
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
