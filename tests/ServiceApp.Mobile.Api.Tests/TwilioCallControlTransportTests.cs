using System.Net;
using System.Net.Http.Headers;
using RoyalApps.Areas.api.Receptionist;

namespace ServiceApp.Mobile.Api.Tests;

public sealed class TwilioCallControlTransportTests
{
    [Fact]
    public async Task EndCallAsync_PostsCompletedStatusUsingBasicAuthentication()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            captured = request;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.twilio.com/2010-04-01/Accounts/AC123/Calls/CA456.json", request.RequestUri!.ToString());
            Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
            var expected = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("AC123:token-test"));
            Assert.Equal(expected, request.Headers.Authorization.Parameter);
            Assert.Equal("Status=completed", await request.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var client = new HttpClient(handler);
        var transport = new TwilioCallControl(client);

        var status = await transport.EndCallAsync("AC123", "token-test", "CA456");

        Assert.Equal((int)HttpStatusCode.NoContent, status);
        Assert.NotNull(captured);
    }

    [Fact]
    public async Task EndCallAsync_ReturnsProviderFailureStatusWithoutRetryingOrMaskingIt()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        using var client = new HttpClient(handler);
        var transport = new TwilioCallControl(client);

        var status = await transport.EndCallAsync("AC123", "token-test", "CA456");

        Assert.Equal((int)HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task EndCallAsync_RejectsMissingCallSidBeforeSending()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var client = new HttpClient(handler);
        var transport = new TwilioCallControl(client);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.EndCallAsync("AC123", "token-test", ""));
        Assert.Equal(0, handler.RequestCount);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _send;
        public int RequestCount { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send)
        {
            _send = send;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return _send(request);
        }
    }
}
