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
}

public interface IUserDetailsRepository
{
    AspNetUserDetails GetByUserId(string userId);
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
            SELECT TOP 1 Id, userid AS UserId, useridcrm AS UserIdCrm, accountidcrm AS AccountIdCrm
            FROM AspNetUserDetails
            WHERE userid = @UserId";
        return conn.QuerySingleOrDefault<AspNetUserDetails>(sql, new { UserId = userId });
    }
}
