using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;

namespace RoyalApps.Infrastructure.Email;

public interface IEmailSender
{
    Task SendAsync(string recipient, string subject, string textBody, CancellationToken ct = default);
}

public sealed class ResendEmailSender : IEmailSender
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;

    public ResendEmailSender(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _configuration = configuration;
    }

    public async Task SendAsync(string recipient, string subject, string textBody, CancellationToken ct = default)
    {
        var apiKey = _configuration["Resend:ApiKey"] ?? _configuration["AppSettings:ResendApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Resend:ApiKey is not configured.");

        var from = _configuration["Resend:From"] ?? "reports@serviceapp.mobi";
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = JsonContent.Create(new
        {
            from,
            to = new[] { recipient },
            subject,
            text = textBody
        });

        using var response = await _httpClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            // Do not log provider response bodies: they may contain recipient data.
            throw new InvalidOperationException($"Email delivery provider returned HTTP {(int)response.StatusCode}.");
        }
    }
}
