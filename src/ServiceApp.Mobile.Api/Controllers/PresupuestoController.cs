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
    [Route("/api/Presupuesto/CreatePaymentIntent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] PresupuestoCreatePaymentIntentRequest request, CancellationToken ct)
    {
        if (request == null)
            return BadRequest(new { status = "invalid", paid = false, message = "Request body is required." });

        var rawPlan = (!string.IsNullOrWhiteSpace(request.Plan) ? request.Plan : request.Tier)?.Trim().ToUpperInvariant();
        var isCompleto = rawPlan == "COMPLETO" || rawPlan == "PRO" || request.DocumentCount >= 3;
        var plan = isCompleto ? "COMPLETO" : "INICIO";
        var docCount = isCompleto ? 3 : 1;
        var countryCode = (!string.IsNullOrWhiteSpace(request.CountryCode) ? request.CountryCode : request.Country)?.Trim().ToUpperInvariant() ?? "ES";

        var (currency, amountMinor) = countryCode switch
        {
            "ES" or "FR" or "DE" or "IT" or "PT" or "NL" or "BE" or "AT" or "IE" => ("EUR", isCompleto ? 999L : 299L),
            "PL" => ("PLN", isCompleto ? 3999L : 1299L),
            "GB" or "UK" => ("GBP", isCompleto ? 899L : 249L),
            "BR" => ("BRL", isCompleto ? 4990L : 1490L),
            _ => ("USD", isCompleto ? 999L : 299L)
        };

        if (request.Amount.HasValue && request.Amount.Value > 0)
            amountMinor = request.Amount.Value;
        if (!string.IsNullOrWhiteSpace(request.Currency))
            currency = request.Currency.Trim().ToUpperInvariant();

        try
        {
            var client = CreateStripeClient();
            var details = _userDetailsRepository.GetByUserId(UserId);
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
                    ["document_number"] = request.DocumentNumber ?? string.Empty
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

        var client = CreateStripeClient();
        var intentService = new PaymentIntentService(client);
        var intent = await intentService.GetAsync(request.PaymentIntentId, cancellationToken: ct);

        if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new
            {
                status = "paid",
                paid = true,
                paymentIntentId = intent.Id,
                amountMinor = intent.Amount,
                currency = intent.Currency?.ToUpperInvariant()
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

        try
        {
            var client = CreateStripeClient();
            var intentService = new PaymentIntentService(client);
            await intentService.CancelAsync(request.PaymentIntentId, cancellationToken: ct);
        }
        catch
        {
            // Ignore if already canceled/succeeded
        }

        return Ok(new { cancelled = true, paymentIntentId = request.PaymentIntentId });
    }
}
