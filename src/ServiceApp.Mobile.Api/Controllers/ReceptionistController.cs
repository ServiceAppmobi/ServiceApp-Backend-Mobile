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

    [HttpGet]
    [Route("/api/billing/plans")]
    public IActionResult ListPlans([FromQuery] string country = null)
    {
        return Ok(Array.Empty<object>());
    }

    [HttpGet]
    [Route("/api/tenants/{tenantId}/billing/usage")]
    public IActionResult GetUsage([FromRoute] string tenantId)
    {
        return Ok(new { tenantId, minutesUsed = 0 });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/subscribe-native")]
    public IActionResult SubscribeNative([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req)
    {
        return Ok(new { tenantId, planId = req?.PlanId });
    }

    [HttpPost]
    [Route("/api/tenants/{tenantId}/billing/checkout")]
    public IActionResult CreateCheckout([FromRoute] string tenantId, [FromBody] ReceptionistCheckoutRequest req)
    {
        return Ok(new { tenantId, planId = req?.PlanId });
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
