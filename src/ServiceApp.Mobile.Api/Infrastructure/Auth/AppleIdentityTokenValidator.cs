using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace RoyalApps.Infrastructure.Auth;

public interface IAppleIdentityTokenValidator
{
    Task<ClaimsPrincipal?> ValidateAsync(string identityToken, CancellationToken ct = default);
}

public sealed class AppleIdentityTokenValidator : IAppleIdentityTokenValidator
{
    private const string AppleIssuer = "https://appleid.apple.com";
    private const string AppleKeysUrl = "https://appleid.apple.com/auth/keys";
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;

    public AppleIdentityTokenValidator(HttpClient httpClient, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _configuration = configuration;
    }

    public async Task<ClaimsPrincipal?> ValidateAsync(string identityToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(identityToken))
            return null;

        var clientId = _configuration["Apple:ClientId"] ?? _configuration["AppleAudience"] ?? "com.izarzadca.bepro";
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("Apple:ClientId must be configured with the Sign in with Apple client identifier.");

        var keysJson = await _httpClient.GetStringAsync(AppleKeysUrl, ct);
        var signingKeys = new JsonWebKeySet(keysJson).GetSigningKeys();
        var validation = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = AppleIssuer,
            ValidateAudience = true,
            ValidAudience = clientId,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = signingKeys,
            ValidateLifetime = true,
            RequireSignedTokens = true,
            ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 },
            ClockSkew = TimeSpan.FromMinutes(2)
        };

        var handler = new JwtSecurityTokenHandler();
        return handler.ValidateToken(identityToken, validation, out _);
    }
}
