using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace RoyalApps.Infrastructure.Identity;

public class LegacyIdentityUser
{
    public string Id { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? PasswordHash { get; set; }
    public string? SecurityStamp { get; set; }
    public string? PhoneNumber { get; set; }
    public bool EmailConfirmed { get; set; }
    public bool PhoneNumberConfirmed { get; set; }
    public bool LockoutEnabled { get; set; }
    public DateTimeOffset? LockoutEndDateUtc { get; set; }
    public int AccessFailedCount { get; set; }
}

public interface ILegacyIdentityService
{
    Task<LegacyIdentityUser?> FindAsync(string userName, string password, CancellationToken ct = default);
    Task<LegacyIdentityUser?> FindByNameAsync(string userName, CancellationToken ct = default);
    Task<LegacyIdentityUser?> FindByEmailAsync(string email, CancellationToken ct = default);
    Task<LegacyIdentityUser?> FindByIdAsync(string userId, CancellationToken ct = default);
    Task<bool> CreateUserAsync(string userName, string password, string? email = null, string? phoneNumber = null, CancellationToken ct = default);
    Task<bool> ChangePasswordAsync(string userId, string currentPassword, string newPassword, CancellationToken ct = default);
    Task<bool> SetPasswordAsync(string userId, string newPassword, CancellationToken ct = default);
    Task<bool> RestorePasswordHashAsync(string userId, string passwordHash, CancellationToken ct = default);
    bool VerifyPasswordHash(string hashedPassword, string password);
    string HashPasswordV2(string password);
}

/// <summary>
/// Full compatibility layer for the legacy ASP.NET Identity v2 SQL Server database (AspNetUsers).
/// Preserves PBKDF2-HMAC-SHA1 (v2) password hash verification so existing Android &amp; iOS users
/// can sign in seamlessly without resetting their passwords.
/// </summary>
public class LegacyIdentityService : ILegacyIdentityService
{
    private readonly IConfiguration _configuration;

    public LegacyIdentityService(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    private SqlConnection CreateConnection()
    {
        var cs = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
        return new SqlConnection(cs);
    }

    public async Task<LegacyIdentityUser?> FindAsync(string userName, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
            return null;

        var user = await FindByNameAsync(userName, ct);
        if (user == null || string.IsNullOrEmpty(user.PasswordHash))
            return null;

        return VerifyPasswordHash(user.PasswordHash, password) ? user : null;
    }

    public async Task<LegacyIdentityUser?> FindByNameAsync(string userName, CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        const string sql = @"
            SELECT TOP 1 Id, UserName, Email, PhoneNumber, PasswordHash, SecurityStamp
            FROM AspNetUsers
            WHERE UserName = @UserName";
        return await conn.QuerySingleOrDefaultAsync<LegacyIdentityUser>(new CommandDefinition(sql, new { UserName = userName }, cancellationToken: ct));
    }

    public async Task<LegacyIdentityUser?> FindByIdAsync(string userId, CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        const string sql = @"
            SELECT TOP 1 Id, UserName, Email, PhoneNumber, PasswordHash, SecurityStamp
            FROM AspNetUsers
            WHERE Id = @Id";
        return await conn.QuerySingleOrDefaultAsync<LegacyIdentityUser>(new CommandDefinition(sql, new { Id = userId }, cancellationToken: ct));
    }

    public async Task<LegacyIdentityUser?> FindByEmailAsync(string email, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;

        await using var conn = CreateConnection();
        const string sql = @"
            SELECT TOP 1 Id, UserName, Email, PhoneNumber, PasswordHash, SecurityStamp
            FROM AspNetUsers
            WHERE LOWER(Email) = LOWER(@Email)";
        return await conn.QuerySingleOrDefaultAsync<LegacyIdentityUser>(
            new CommandDefinition(sql, new { Email = email.Trim() }, cancellationToken: ct));
    }

    public async Task<bool> CreateUserAsync(string userName, string password, string? email = null, string? phoneNumber = null, CancellationToken ct = default)
    {
        var existing = await FindByNameAsync(userName, ct);
        if (existing != null) return false;

        var id = Guid.NewGuid().ToString();
        var hash = HashPasswordV2(password);
        var stamp = Guid.NewGuid().ToString();

        await using var conn = CreateConnection();
        const string sql = @"
            INSERT INTO AspNetUsers (Id, UserName, Email, PhoneNumber, PasswordHash, SecurityStamp, Discriminator)
            VALUES (@Id, @UserName, @Email, @PhoneNumber, @PasswordHash, @SecurityStamp, 'ApplicationUser')";
        var rows = await conn.ExecuteAsync(new CommandDefinition(sql, new
        {
            Id = id,
            UserName = userName,
            Email = email,
            PhoneNumber = phoneNumber,
            PasswordHash = hash,
            SecurityStamp = stamp
        }, cancellationToken: ct));
        return rows > 0;
    }

    public async Task<bool> ChangePasswordAsync(string userId, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        var user = await FindByIdAsync(userId, ct);
        if (user == null || string.IsNullOrEmpty(user.PasswordHash)) return false;
        if (!VerifyPasswordHash(user.PasswordHash, currentPassword)) return false;

        return await SetPasswordAsync(userId, newPassword, ct);
    }

    public async Task<bool> SetPasswordAsync(string userId, string newPassword, CancellationToken ct = default)
    {
        var hash = HashPasswordV2(newPassword);
        var stamp = Guid.NewGuid().ToString();

        await using var conn = CreateConnection();
        const string sql = @"
            UPDATE AspNetUsers
            SET PasswordHash = @PasswordHash, SecurityStamp = @SecurityStamp
            WHERE Id = @Id";
        var rows = await conn.ExecuteAsync(new CommandDefinition(sql, new
        {
            Id = userId,
            PasswordHash = hash,
            SecurityStamp = stamp
        }, cancellationToken: ct));
        return rows > 0;
    }

    public async Task<bool> RestorePasswordHashAsync(string userId, string passwordHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(passwordHash)) return false;

        await using var conn = CreateConnection();
        const string sql = @"
            UPDATE AspNetUsers
            SET PasswordHash = @PasswordHash, SecurityStamp = @SecurityStamp
            WHERE Id = @Id";
        var rows = await conn.ExecuteAsync(new CommandDefinition(sql, new
        {
            Id = userId,
            PasswordHash = passwordHash,
            SecurityStamp = Guid.NewGuid().ToString()
        }, cancellationToken: ct));
        return rows > 0;
    }

    /// <summary>
    /// Verifies ASP.NET Identity v2 (0x00, PBKDF2-HMAC-SHA1, 1000 iter, 16-byte salt, 32-byte subkey)
    /// and v3 (0x01) password hashes.
    /// </summary>
    public bool VerifyPasswordHash(string hashedPassword, string password)
    {
        if (string.IsNullOrEmpty(hashedPassword) || password == null)
            return false;

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(hashedPassword);
        }
        catch (FormatException)
        {
            return false;
        }

        if (decoded.Length == 0) return false;

        // ASP.NET Identity v2 format: [0x00] [16-byte salt] [32-byte subkey]
        if (decoded[0] == 0x00 && decoded.Length == 49)
        {
            var salt = new byte[16];
            Buffer.BlockCopy(decoded, 1, salt, 0, 16);
            var expectedSubkey = new byte[32];
            Buffer.BlockCopy(decoded, 17, expectedSubkey, 0, 32);

            var actualSubkey = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1000, HashAlgorithmName.SHA1, 32);
            return CryptographicOperations.FixedTimeEquals(actualSubkey, expectedSubkey);
        }

        // ASP.NET Identity v3 format: [0x01] [4-byte prf] [4-byte iter] [4-byte saltLen] [salt] [subkey]
        if (decoded[0] == 0x01 && decoded.Length >= 13)
        {
            uint prf = ReadNetworkByteOrder(decoded, 1);
            int iterCount = (int)ReadNetworkByteOrder(decoded, 5);
            int saltLength = (int)ReadNetworkByteOrder(decoded, 9);
            if (saltLength < 16 || decoded.Length < 13 + saltLength) return false;

            var salt = new byte[saltLength];
            Buffer.BlockCopy(decoded, 13, salt, 0, saltLength);
            int subkeyLength = decoded.Length - 13 - saltLength;
            if (subkeyLength < 16) return false;

            var expectedSubkey = new byte[subkeyLength];
            Buffer.BlockCopy(decoded, 13 + saltLength, expectedSubkey, 0, subkeyLength);

            var hashAlg = prf switch
            {
                0 => HashAlgorithmName.SHA1,
                1 => HashAlgorithmName.SHA256,
                2 => HashAlgorithmName.SHA512,
                _ => HashAlgorithmName.SHA256
            };

            var actualSubkey = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterCount, hashAlg, subkeyLength);
            return CryptographicOperations.FixedTimeEquals(actualSubkey, expectedSubkey);
        }

        return false;
    }

    public string HashPasswordV2(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var subkey = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1000, HashAlgorithmName.SHA1, 32);
        var output = new byte[49];
        output[0] = 0x00;
        Buffer.BlockCopy(salt, 0, output, 1, 16);
        Buffer.BlockCopy(subkey, 0, output, 17, 32);
        return Convert.ToBase64String(output);
    }

    private static uint ReadNetworkByteOrder(byte[] buffer, int offset)
    {
        return ((uint)buffer[offset + 0] << 24)
             | ((uint)buffer[offset + 1] << 16)
             | ((uint)buffer[offset + 2] << 8)
             | buffer[offset + 3];
    }
}
