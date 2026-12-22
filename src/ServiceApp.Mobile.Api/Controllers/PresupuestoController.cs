using System.Net;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Areas.api.Consts;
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

    private async Task<(AspNetUserDetails Details, Guid ContactId, string CustomerId)> GetPaymentContextAsync(CancellationToken ct)
    {
        var details = _userDetailsRepository.GetByUserId(UserId);
        if (details == null || !Guid.TryParse(details.UserIdCrm, out var contactId))
            return (null, Guid.Empty, null);

        var customerId = details.StripeCustomerId;
        if (string.IsNullOrWhiteSpace(customerId))
        {
            customerId = await _accountRepository.AddUserToStripeAsync(contactId, ct);
            if (!string.IsNullOrWhiteSpace(customerId))
                _userDetailsRepository.SetStripeCustomerId(UserId, customerId);
        }
        return (details, contactId, customerId);
    }

    private static string ResolveCountryCode(string countryName)
    {
        if (string.IsNullOrWhiteSpace(countryName))
            return null;

        var regions = CultureInfo.GetCultures(CultureTypes.SpecificCultures)
            .Select(culture => { try { return new RegionInfo(culture.Name); } catch { return null; } })
            .Where(region => region != null)
            .GroupBy(region => region.TwoLetterISORegionName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First());

        var match = regions.FirstOrDefault(region =>
            string.Equals(region.EnglishName, countryName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(region.NativeName, countryName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(region.DisplayName, countryName, StringComparison.OrdinalIgnoreCase));
        return match?.TwoLetterISORegionName;
    }

    private static bool PaymentBelongsToUser(PaymentIntent intent, AspNetUserDetails details)
    {
        return intent != null && details != null &&
            string.Equals(intent.CustomerId, details.StripeCustomerId, StringComparison.OrdinalIgnoreCase) &&
            intent.Metadata != null &&
            intent.Metadata.TryGetValue("user_id", out var userId) &&
            string.Equals(userId, details.UserIdCrm, StringComparison.OrdinalIgnoreCase);
    }

    [HttpPost]
    [Route("/api/Presupuesto/CreatePaymentIntent")]
    public async Task<IActionResult> CreatePaymentIntent([FromBody] PresupuestoCreatePaymentIntentRequest request, CancellationToken ct)
    {
        if (request == null)
            return BadRequest(new { status = "invalid", paid = false, message = "Request body is required." });

        var paymentContext = await GetPaymentContextAsync(ct);
        if (paymentContext.Details == null || string.IsNullOrWhiteSpace(paymentContext.CustomerId))
            return ErrorResponse(CommonConsts.E515, HttpStatusCode.Unauthorized);

        var profile = _accountRepository.GetUserData(paymentContext.ContactId, Culture);
        var countryCode = ResolveCountryCode(profile?.Country);
        if (string.IsNullOrWhiteSpace(countryCode))
            return ErrorResponse(CommonConsts.E560, HttpStatusCode.BadRequest);

        var rawPlan = (!string.IsNullOrWhiteSpace(request.Plan) ? request.Plan : request.Tier)?.Trim().ToUpperInvariant();
        var isCompleto = rawPlan == "COMPLETO" || rawPlan == "PRO" || request.DocumentCount >= 3;
        var plan = isCompleto ? "COMPLETO" : "INICIO";
        var docCount = isCompleto ? 3 : 1;

        var (currency, amountMinor) = countryCode switch
        {
            "ES" or "FR" or "DE" or "IT" or "PT" or "NL" or "BE" or "AT" or "IE" => ("EUR", isCompleto ? 999L : 299L),
            "PL" => ("PLN", isCompleto ? 3999L : 1299L),
            "GB" => ("GBP", isCompleto ? 899L : 249L),
            "BR" => ("BRL", isCompleto ? 4990L : 1490L),
            _ => ("USD", isCompleto ? 999L : 299L)
        };

        try
        {
            var client = CreateStripeClient();
            var intentService = new PaymentIntentService(client);
            var paymentIntent = await intentService.CreateAsync(new PaymentIntentCreateOptions
            {
                Amount = amountMinor,
                Currency = currency.ToLowerInvariant(),
                Customer = paymentContext.CustomerId,
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true },
                Metadata = new Dictionary<string, string>
                {
                    ["purpose"] = "presupuesto",
                    ["user_id"] = paymentContext.Details.UserIdCrm,
                    ["plan"] = plan,
                    ["document_count"] = docCount.ToString(CultureInfo.InvariantCulture),
                    ["country_code"] = countryCode,
                    ["company_email"] = request.CompanyEmail ?? string.Empty,
                    ["client_email"] = request.ClientEmail ?? string.Empty,
                    ["document_number"] = request.DocumentNumber ?? string.Empty
                }
            }, cancellationToken: ct);

            var ephemeralKeySecret = string.Empty;
            try
            {
                var ephemeralKey = await new EphemeralKeyService(client).CreateAsync(new EphemeralKeyCreateOptions
                {
                    Customer = paymentContext.CustomerId,
                    StripeVersion = "2024-06-20"
                }, cancellationToken: ct);
                ephemeralKeySecret = ephemeralKey.Secret ?? string.Empty;
            }
            catch { }

            return Ok(new
            {
                status = "pending_payment",
                paid = false,
                clientSecret = paymentIntent.ClientSecret,
                paymentIntentId = paymentIntent.Id,
                customerId = paymentContext.CustomerId,
                ephemeralKeySecret,
                customer = new { id = paymentContext.CustomerId, ephemeralKeySecret },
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

        var paymentContext = await GetPaymentContextAsync(ct);
        if (paymentContext.Details == null || string.IsNullOrWhiteSpace(paymentContext.CustomerId))
            return ErrorResponse(CommonConsts.E515, HttpStatusCode.Unauthorized);

        var intentService = new PaymentIntentService(CreateStripeClient());
        var intent = await intentService.GetAsync(request.PaymentIntentId, cancellationToken: ct);
        if (!PaymentBelongsToUser(intent, paymentContext.Details))
            return NotFound(new { status = "not_found", paid = false, message = "Payment was not found for this account." });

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

        var paymentContext = await GetPaymentContextAsync(ct);
        if (paymentContext.Details == null || string.IsNullOrWhiteSpace(paymentContext.CustomerId))
            return ErrorResponse(CommonConsts.E515, HttpStatusCode.Unauthorized);

        try
        {
            var intentService = new PaymentIntentService(CreateStripeClient());
            var intent = await intentService.GetAsync(request.PaymentIntentId, cancellationToken: ct);
            if (!PaymentBelongsToUser(intent, paymentContext.Details))
                return NotFound(new { status = "not_found", cancelled = false, message = "Payment was not found for this account." });

            if (string.Equals(intent.Status, "succeeded", StringComparison.OrdinalIgnoreCase))
                return Conflict(new { status = "succeeded", cancelled = false, paid = true, paymentIntentId = intent.Id });

            if (!string.Equals(intent.Status, "canceled", StringComparison.OrdinalIgnoreCase))
                intent = await intentService.CancelAsync(intent.Id, cancellationToken: ct);

            return Ok(new { status = intent.Status, cancelled = string.Equals(intent.Status, "canceled", StringComparison.OrdinalIgnoreCase), paid = false, paymentIntentId = intent.Id });
        }
        catch (StripeException ex)
        {
            return BadRequest(new { status = "error", cancelled = false, message = ex.Message });
        }
    }
}
