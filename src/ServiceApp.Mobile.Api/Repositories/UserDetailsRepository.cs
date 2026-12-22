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
}

public interface IUserDetailsRepository
{
    AspNetUserDetails GetByUserId(string userId);
    AspNetUserDetails GetByLoginOrEmail(string login, string email);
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
            SELECT TOP 1 userid AS UserId, useridcrm AS UserIdCrm
            FROM AspNetUserDetails
            WHERE userid = @UserId";
        return conn.QuerySingleOrDefault<AspNetUserDetails>(sql, new { UserId = userId });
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
                userphone AS UserPhone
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
