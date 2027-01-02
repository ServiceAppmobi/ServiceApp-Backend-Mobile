using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace RoyalApps.Repositories;

// Serialize payment fulfillment across all instances of the mobile API. Never
// fall back to a process-local lock in production (two instances could charge
// or dispatch the same operation). The existing mobile SQL DB is required.
public sealed class PaymentOperationLock : IAsyncDisposable
{
    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;
    private PaymentOperationLock(SqlConnection connection, SqlTransaction transaction)
        => (_connection, _transaction) = (connection, transaction);

    public static async Task<PaymentOperationLock> AcquireAsync(IConfiguration config, string resource, CancellationToken ct)
    {
        var cs = config.GetConnectionString("DefaultConnection")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs) || cs.Contains("REPLACE_ON_SERVER") || cs.Contains("__SQL_CONNECTION_STRING__"))
            throw new InvalidOperationException("Payment coordination database is not configured.");
        var connection = new SqlConnection(cs);
        try
        {
            await connection.OpenAsync(ct);
            var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DECLARE @result int; EXEC @result = sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000; SELECT @result;";
            command.Parameters.AddWithValue("@resource", "serviceapp-mobile:" + resource);
            var result = Convert.ToInt32(await command.ExecuteScalarAsync(ct));
            if (result < 0) throw new InvalidOperationException("Payment operation is busy; retry shortly.");
            return new PaymentOperationLock(connection, transaction);
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _transaction.RollbackAsync(); }
        finally { await _transaction.DisposeAsync(); await _connection.DisposeAsync(); }
    }
}
