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
    public string StripeCustomerId { get; set; }
}

public interface IUserDetailsRepository
{
    AspNetUserDetails GetByUserId(string userId);
    string GetStripeCustomerIdByCrmContact(Guid contactId);
    void SaveStripeCustomerIdByCrmContact(Guid contactId, string stripeCustomerId);
}

public class UserDetailsRepository : IUserDetailsRepository
{
    private readonly IConfiguration _configuration;

    public UserDetailsRepository(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public string GetStripeCustomerIdByCrmContact(Guid contactId)
    {
        var cs = _configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
        using var conn = new SqlConnection(cs);
        return conn.QuerySingleOrDefault<string>("SELECT TOP 1 stripecustomerid FROM AspNetUserDetails WHERE useridcrm = @ContactId", new { ContactId = contactId.ToString() });
    }

    public void SaveStripeCustomerIdByCrmContact(Guid contactId, string stripeCustomerId)
    {
        if (contactId == Guid.Empty || string.IsNullOrWhiteSpace(stripeCustomerId)) throw new ArgumentException("CRM contact and Stripe customer are required.");
        var cs = _configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
        using var conn = new SqlConnection(cs);
        var affected = conn.Execute("UPDATE AspNetUserDetails SET stripecustomerid = @StripeCustomerId WHERE useridcrm = @ContactId", new { StripeCustomerId = stripeCustomerId, ContactId = contactId.ToString() });
        if (affected == 0) throw new InvalidOperationException("Stripe customer could not be linked to the authenticated user.");
    }
    public AspNetUserDetails GetByUserId(string userId)
    {
        var cs = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

        using var conn = new SqlConnection(cs);
        const string sql = @"
            SELECT TOP 1 userid AS UserId, useridcrm AS UserIdCrm, stripecustomerid AS StripeCustomerId
            FROM AspNetUserDetails
            WHERE userid = @UserId";
        return conn.QuerySingleOrDefault<AspNetUserDetails>(sql, new { UserId = userId });
    }
}
