using System.Data;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RoyalApps.Areas.API.Models;

namespace RoyalApps.Repositories;

public interface IProviderArrivalRepository
{
    Task<bool> SaveLocationAsync(
        Guid orderId,
        Guid providerContactId,
        ArrivalLocationRequest request,
        bool outerInside,
        bool innerInside,
        DateTimeOffset receivedUtc,
        CancellationToken ct = default);
}

public sealed class ProviderArrivalRepository : IProviderArrivalRepository
{
    private readonly IConfiguration _configuration;

    public ProviderArrivalRepository(IConfiguration configuration) => _configuration = configuration;

    public async Task<bool> SaveLocationAsync(
        Guid orderId,
        Guid providerContactId,
        ArrivalLocationRequest request,
        bool outerInside,
        bool innerInside,
        DateTimeOffset receivedUtc,
        CancellationToken ct = default)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection")
            ?? _configuration["ConnectionStrings:DefaultConnection"];
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);

        try
        {
            string body;
            await using (var read = new SqlCommand(
                "SELECT Body FROM dbo.ServiceAppArrivalState WITH (UPDLOCK, HOLDLOCK) WHERE OrderId = @OrderId",
                connection, transaction))
            {
                read.Parameters.Add("@OrderId", SqlDbType.UniqueIdentifier).Value = orderId;
                var existing = await read.ExecuteScalarAsync(ct);
                body = existing as string;
            }

            JObject state;
            if (string.IsNullOrWhiteSpace(body))
            {
                state = new JObject
                {
                    ["Revision"] = "1",
                    ["Provider"] = providerContactId.ToString("D"),
                    ["Outer"] = new JObject { ["Inside"] = false, ["CandidateUtc"] = JValue.CreateNull() },
                    ["Inner"] = new JObject { ["Inside"] = false, ["CandidateUtc"] = JValue.CreateNull() },
                    ["Last"] = JValue.CreateNull(),
                    ["Arrived"] = false
                };
            }
            else
            {
                state = JObject.Parse(body);
                state["Provider"] = providerContactId.ToString("D");
                if (state["Revision"] == null)
                    state["Revision"] = "1";
            }

            static void UpdateRing(JObject state, string key, bool inside, DateTimeOffset capturedUtc)
            {
                if (state[key] is not JObject ring)
                {
                    ring = new JObject { ["Inside"] = false, ["CandidateUtc"] = JValue.CreateNull() };
                    state[key] = ring;
                }

                var wasInside = ring["Inside"]?.Value<bool>() ?? false;
                ring["Inside"] = inside;
                if (inside && !wasInside)
                    ring["CandidateUtc"] = capturedUtc.ToUniversalTime().ToString("O");
                else if (!inside)
                    ring["CandidateUtc"] = JValue.CreateNull();
            }

            UpdateRing(state, "Outer", outerInside, request.CapturedUtc!.Value);
            UpdateRing(state, "Inner", innerInside, request.CapturedUtc!.Value);
            state["Last"] = new JObject
            {
                ["Latitude"] = request.Latitude,
                ["Longitude"] = request.Longitude,
                ["Accuracy"] = request.Accuracy,
                ["CapturedUtc"] = request.CapturedUtc.Value.ToUniversalTime().ToString("O"),
                ["ReceivedUtc"] = receivedUtc.ToUniversalTime().ToString("O"),
                ["Mock"] = request.Mock
            };
            var arrived = (state["Arrived"]?.Value<bool>() ?? false) || innerInside;
            state["Arrived"] = arrived;

            var serialized = state.ToString(Formatting.None);
            await using (var write = new SqlCommand(@"
IF EXISTS (SELECT 1 FROM dbo.ServiceAppArrivalState WHERE OrderId = @OrderId)
    UPDATE dbo.ServiceAppArrivalState SET Body = @Body, UpdatedUtc = @UpdatedUtc WHERE OrderId = @OrderId;
ELSE
    INSERT INTO dbo.ServiceAppArrivalState (OrderId, Body, UpdatedUtc) VALUES (@OrderId, @Body, @UpdatedUtc);",
                connection, transaction))
            {
                write.Parameters.Add("@OrderId", SqlDbType.UniqueIdentifier).Value = orderId;
                write.Parameters.Add("@Body", SqlDbType.NVarChar, -1).Value = serialized;
                write.Parameters.Add("@UpdatedUtc", SqlDbType.DateTimeOffset).Value = receivedUtc.ToUniversalTime();
                await write.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
            return arrived;
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }
}
