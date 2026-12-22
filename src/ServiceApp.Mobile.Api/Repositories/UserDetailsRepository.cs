using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace RoyalApps.Repositories;

public class AspNetUserDetails
{
    public int Id { get; set; }
    public string UserId { get; set; }
    public string UserIdCrm { get; set; }
    public string AccountIdCrm { get; set; }
    public string UserName { get; set; }
    public string UserEmail { get; set; }
    public string UserPhone { get; set; }
    public string StripeCustomerId { get; set; }
}

public interface IUserDetailsRepository
{
    AspNetUserDetails GetByUserId(string userId);
    AspNetUserDetails GetByLoginOrEmail(string login, string email);
    void SetStripeCustomerId(string userId, string stripeCustomerId);
}

public class UserDetailsRepository : IUserDetailsRepository
{
    private readonly IConfiguration _configuration;

    public UserDetailsRepository(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public AspNetUserDetails GetByUserId(string userId)
    {
        var cs = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

        using var conn = new SqlConnection(cs);
        const string sql = @"
            SELECT TOP 1 userid AS UserId, useridcrm AS UserIdCrm, StripeCustomerId
            FROM AspNetUserDetails
            WHERE userid = @UserId";
        return conn.QuerySingleOrDefault<AspNetUserDetails>(sql, new { UserId = userId });
    }

    public void SetStripeCustomerId(string userId, string stripeCustomerId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(stripeCustomerId))
            throw new ArgumentException("User ID and Stripe customer ID are required.");

        var cs = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

        using var conn = new SqlConnection(cs);
        const string sql = @"
            UPDATE AspNetUserDetails
            SET StripeCustomerId = @StripeCustomerId
            WHERE userid = @UserId";
        var affected = conn.Execute(sql, new { UserId = userId, StripeCustomerId = stripeCustomerId });
        if (affected != 1)
            throw new InvalidOperationException("The Stripe customer ID could not be saved for the authenticated user.");
    }

    public AspNetUserDetails GetByLoginOrEmail(string login, string email)
    {
        var cs = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

        using var conn = new SqlConnection(cs);
        const string sql = @"
            SELECT TOP 1
                userid AS UserId,
                useridcrm AS UserIdCrm,
                accountidcrm AS AccountIdCrm,
                username AS UserName,
                useremail AS UserEmail,
                userphone AS UserPhone,
                StripeCustomerId
            FROM AspNetUserDetails
            WHERE (@Email IS NOT NULL AND LOWER(useremail) = LOWER(@Email))
               OR (@Email IS NULL AND username = @Login)";
        return conn.QuerySingleOrDefault<AspNetUserDetails>(sql, new
        {
            Login = login,
            Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim()
        });
    }
}
