using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using RoyalApps.Areas.api.Consts;
using RoyalApps.Areas.API.Models;

namespace RoyalApps.Infrastructure.Auth;

public interface IOAuthTokenService
{
    TokenResponseModel CreateToken(string userId, string userName, int? accountTypeId);
    ClaimsPrincipal? ValidateToken(string token);
    SymmetricSecurityKey GetSigningKey();
    string Issuer { get; }
    string Audience { get; }
}

/// <summary>
/// Issues and validates Bearer JWT tokens matching the legacy OWIN /Token endpoint contract
/// (12-day expiration, userName, accountTypeId, .issued, .expires).
/// </summary>
public class OAuthTokenService : IOAuthTokenService
{
    private readonly IConfiguration _configuration;
    private static readonly TimeSpan DefaultExpiry = TimeSpan.FromDays(12);

    public OAuthTokenService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public string Issuer => _configuration["Jwt:Issuer"] ?? "ServiceApp.Mobile.Api";
    public string Audience => _configuration["Jwt:Audience"] ?? "ServiceApp.Mobile.Clients";

    public SymmetricSecurityKey GetSigningKey()
    {
        var secret = _configuration["Jwt:SigningKey"]
            ?? _configuration["AppSettings:JwtSigningKey"]
            ?? "ServiceApp-Dev-SigningKey-Replace-In-Production-At-Least-32-Chars!";
        if (secret.Length < 32)
        {
            secret = secret.PadRight(32, '0');
        }
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
    }

    public TokenResponseModel CreateToken(string userId, string userName, int? accountTypeId)
    {
        var now = DateTime.UtcNow;
        var expires = now.Add(DefaultExpiry);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, userName),
            new(JwtRegisteredClaimNames.Sub, userId),
            new(JwtRegisteredClaimNames.UniqueName, userName),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        };

        if (accountTypeId.HasValue)
        {
            claims.Add(new Claim(CommonConsts.ClaimsRoleName, accountTypeId.Value.ToString()));
        }

        var creds = new SigningCredentials(GetSigningKey(), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: claims,
            notBefore: now,
            expires: expires,
            signingCredentials: creds);

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        return new TokenResponseModel
        {
            AccessToken = accessToken,
            TokenType = "bearer",
            ExpiresIn = (int)DefaultExpiry.TotalSeconds - 1,
            UserName = userName,
            AccountTypeId = accountTypeId.HasValue ? accountTypeId.Value.ToString() : string.Empty,
            Issued = now.ToString("R"),
            Expires = expires.ToString("R")
        };
    }

    public ClaimsPrincipal? ValidateToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var handler = new JwtSecurityTokenHandler();
            var parameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = GetSigningKey(),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(2)
            };
            return handler.ValidateToken(token, parameters, out _);
        }
        catch
        {
            return null;
        }
    }
}
