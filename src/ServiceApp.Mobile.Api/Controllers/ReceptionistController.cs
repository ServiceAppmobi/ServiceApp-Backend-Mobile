using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RoyalApps.Areas.API.Models;

namespace RoyalApps.Areas.API;

[AllowAnonymous]
public class ReceptionistController : ApiControllerBase
{
    [HttpPost]
    [Route("/api/tenants/provision")]
    public IActionResult ProvisionTenant([FromBody] ReceptionistProvisionRequest req)
    {
        return Ok(new { tenantId = Guid.NewGuid().ToString("N"), businessName = req?.BusinessName, status = "provisioned" });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}")]
    public IActionResult GetTenant([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, status = "active" });
    }

    [HttpPut]
    [Route("/api/tenants/{tenantId}/config")]
    public IActionResult SaveConfig([FromRoute] string tenantId, [FromBody] ReceptionistConfigDto config)
    {
        return Ok(new { tenantId, saved = true, config });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/push-token")]
    public IActionResult RegisterPushToken([FromRoute] string tenantId, [FromBody] ReceptionistPushTokenRequest req)
    {
        return Ok(new { tenantId, registered = true });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/voices")]
    public IActionResult ListVoices([FromRoute] string tenantId)
    {
        return Ok(Array.Empty<object>());
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/live-token")]
    public IActionResult CreateLiveToken([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, token = string.Empty });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/voice-preview")]
    public IActionResult VoicePreview([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, status = "ok" });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/calls")]
    public IActionResult ListCalls([FromRoute] string tenantId)
    {
        return Ok(Array.Empty<object>());
    }

    [HttpPut]
    [Route("/api/tenants/{tenantId}/calls/{callId}")]
    public IActionResult UpdateCallStatus([FromRoute] string tenantId, [FromRoute] string callId, [FromBody] ReceptionistUpdateCallStatusRequest req)
    {
        return Ok(new { tenantId, callId, status = req?.Status });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/bookings")]
    public IActionResult ListBookings([FromRoute] string tenantId)
    {
        return Ok(Array.Empty<object>());
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/forwarding")]
    public IActionResult GetForwarding([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, enabled = false });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/forwarding/verify")]
    public IActionResult VerifyForwarding([FromRoute] string tenantId, [FromQuery] string since = null)
    {
        return Ok(new { tenantId, verified = false, since });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/calendar/google/url")]
    public IActionResult GetGoogleCalendarUrl([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, url = string.Empty });
    }

    private Stripe.StripeClient CreateStripeClient()
    {
        var key = HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["AppSettings:StripeSecretKey"]
            ?? HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(key) || key.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("StripeSecretKey is not configured.");
        return new Stripe.StripeClient(key);
    }

    private static (string Id, string Name, int Minutes, long AmountMinor, string Currency) ResolveReceptionistPlan(string planId, string currency)
    {
        var p = (planId ?? "starter").Trim().ToLowerInvariant();
        var cur = string.IsNullOrWhiteSpace(currency) ? "eur" : currency.Trim().ToLowerInvariant();
        return p switch
        {
            "pro" => ("pro", "Pro", 300, 5900L, cur),
            "business" => ("business", "Business", 800, 11900L, cur),
            _ => ("starter", "Starter", 100, 2900L, cur)
        };
    }

    [HttpGet]
    [Route("/api/billing/plans")]
    public IActionResult ListPlans([FromQuery] string country = null)
    {
        return Ok(new[]
        {
            new { id = "starter", name = "Starter", minutes = 100, amountMinor = 2900, currency = "EUR" },
            new { id = "pro", name = "Pro", minutes = 300, amountMinor = 5900, currency = "EUR" },
            new { id = "business", name = "Business", minutes = 800, amountMinor = 11900, currency = "EUR" }
        });
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/billing/usage")]
    public IActionResult GetUsage([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, minutesUsed = 0 });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/subscribe-native")]
    public async Task<IActionResult> SubscribeNative([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        var plan = ResolveReceptionistPlan(req?.PlanId, req?.Currency);
        var client = CreateStripeClient();

        var customerService = new Stripe.CustomerService(client);
        var customer = await customerService.CreateAsync(new Stripe.CustomerCreateOptions
        {
            Name = $"Tenant {tenantId}",
            Metadata = new Dictionary<string, string> { ["tenant_id"] = tenantId }
        }, cancellationToken: ct);

        var intentService = new Stripe.PaymentIntentService(client);
        var intent = await intentService.CreateAsync(new Stripe.PaymentIntentCreateOptions
        {
            Amount = plan.AmountMinor,
            Currency = plan.Currency,
            Customer = customer.Id,
            Description = $"ServiceApp AI Receptionist - {plan.Name} ({plan.Minutes} min/mo)",
            AutomaticPaymentMethods = new Stripe.PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true },
            Metadata = new Dictionary<string, string>
            {
                ["purpose"] = "receptionist_subscription",
                ["tenant_id"] = tenantId,
                ["plan_id"] = plan.Id
            }
        }, cancellationToken: ct);

        var ephemeralKeySecret = string.Empty;
        try
        {
            var ephService = new Stripe.EphemeralKeyService(client);
            var eph = await ephService.CreateAsync(new Stripe.EphemeralKeyCreateOptions
            {
                Customer = customer.Id,
                StripeVersion = "2024-06-20"
            }, cancellationToken: ct);
            ephemeralKeySecret = eph.Secret ?? string.Empty;
        }
        catch
        {
            ephemeralKeySecret = string.Empty;
        }

        return Ok(new
        {
            tenantId,
            planId = plan.Id,
            clientSecret = intent.ClientSecret,
            paymentIntentId = intent.Id,
            customerId = customer.Id,
            ephemeralKeySecret,
            amountMinor = plan.AmountMinor,
            currency = plan.Currency.ToUpperInvariant()
        });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/checkout")]
    public async Task<IActionResult> CreateCheckout([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req, CancellationToken ct)
    {
        var plan = ResolveReceptionistPlan(req?.PlanId, req?.Currency);
        var client = CreateStripeClient();

        var sessionService = new Stripe.Checkout.SessionService(client);
        var session = await sessionService.CreateAsync(new Stripe.Checkout.SessionCreateOptions
        {
            Mode = "subscription",
            SuccessUrl = "https://api-mobile-eu.propertiesplatform.com/health?checkout=success",
            CancelUrl = "https://api-mobile-eu.propertiesplatform.com/health?checkout=cancel",
            LineItems = new List<Stripe.Checkout.SessionLineItemOptions>
            {
                new()
                {
                    Quantity = 1,
                    PriceData = new Stripe.Checkout.SessionLineItemPriceDataOptions
                    {
                        Currency = plan.Currency,
                        UnitAmount = plan.AmountMinor,
                        Recurring = new Stripe.Checkout.SessionLineItemPriceDataRecurringOptions { Interval = "month" },
                        ProductData = new Stripe.Checkout.SessionLineItemPriceDataProductDataOptions
                        {
                            Name = $"ServiceApp AI Receptionist - {plan.Name}"
                        }
                    }
                }
            },
            Metadata = new Dictionary<string, string>
            {
                ["tenant_id"] = tenantId,
                ["plan_id"] = plan.Id
            }
        }, cancellationToken: ct);

        return Ok(new { tenantId, planId = plan.Id, sessionId = session.Id, url = session.Url });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/pix")]
    public IActionResult CreatePix([FromRoute] string tenantId, [FromBody] ReceptionistPixRequest req)
    {
        return Ok(new { tenantId, planId = req?.PlanId });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/verify")]
    public IActionResult VerifyPayment([FromRoute] string tenantId, [FromBody] ReceptionistVerifyPaymentRequest req)
    {
        return Ok(new { tenantId, verified = false });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/cancel")]
    public IActionResult CancelSubscription([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, cancelled = true });
    }

    [HttpPost]
    [Route("/api/billing/stripe-webhook")]
    public IActionResult StripeWebhook()
    {
        return Ok(new { received = true });
    }

    [HttpPost]
    [HttpGet]
    [Route("/api/receptionist/twilio/voice")]
    public IActionResult TwilioVoice()
    {
        return Content("<Response><Say>ServiceApp AI Receptionist</Say></Response>", "application/xml");
    }
}
