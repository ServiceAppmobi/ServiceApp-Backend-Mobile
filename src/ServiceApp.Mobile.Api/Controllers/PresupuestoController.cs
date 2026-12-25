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

    [HttpPost]
    [Route("/api/Presupuesto/Prices")]
    public IActionResult GetPrices([FromBody] PresupuestoCreatePaymentIntentRequest request)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var crmContactId))
            return Unauthorized(new { status = "invalid_user", message = "A verified CRM user profile is required." });

        var countryCode = _accountRepository.GetCountryCode(crmContactId)?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(countryCode))
            return BadRequest(new { status = "country_required", message = "A country must be set on the verified CRM profile." });

        static object Price(long amountMinor, string currency) => new { amountMinor, currency, displayAmount = (string)null };
        var inicio = countryCode switch
        {
            "ES" or "FR" or "DE" or "IT" or "PT" or "NL" or "BE" or "AT" or "IE" => Price(299, "EUR"),
            "PL" => Price(1299, "PLN"),
            "GB" or "UK" => Price(249, "GBP"),
            "BR" => Price(1490, "BRL"),
            _ => Price(299, "USD")
        };
        var completo = countryCode switch
        {
            "ES" or "FR" or "DE" or "IT" or "PT" or "NL" or "BE" or "AT" or "IE" => Price(999, "EUR"),
            "PL" => Price(3999, "PLN"),
            "GB" or "UK" => Price(899, "GBP"),
            "BR" => Price(4990, "BRL"),
            _ => Price(999, "USD")
        };
        return Ok(new { inicio, completo, countryCode });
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

        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var crmContactId))
            return Unauthorized(new { status = "invalid_user", paid = false, message = "A verified CRM user profile is required." });

        var trustedCountryCode = _accountRepository.GetCountryCode(crmContactId);
        if (string.IsNullOrWhiteSpace(trustedCountryCode))
            return BadRequest(new { status = "country_required", paid = false, message = "A country must be set on the verified CRM profile." });

        // Pricing country is the provider's verified CRM country. The country
        // submitted by the mobile form is the document's legal/jurisdiction
        // country and may legitimately differ (e.g. Spanish provider, Brazilian client).
        var countryCode = trustedCountryCode;

        var (currency, amountMinor) = countryCode switch
        {
            "ES" or "FR" or "DE" or "IT" or "PT" or "NL" or "BE" or "AT" or "IE" => ("EUR", isCompleto ? 999L : 299L),
            "PL" => ("PLN", isCompleto ? 3999L : 1299L),
            "GB" or "UK" => ("GBP", isCompleto ? 899L : 249L),
            "BR" => ("BRL", isCompleto ? 4990L : 1490L),
            _ => ("USD", isCompleto ? 999L : 299L)
        };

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
                Email = request.CompanyEmail,
                Limit = 1
            }, cancellationToken: ct);

            if (existingCustomers.Data.Count > 0)
            {
                customerId = existingCustomers.Data[0].Id;
            }
            else
            {
                var createdCustomer = await customerService.CreateAsync(new CustomerCreateOptions
                {
                    Email = request.CompanyEmail,
                    Name = UserName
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
