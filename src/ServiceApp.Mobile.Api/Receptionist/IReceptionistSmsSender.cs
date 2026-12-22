using Twilio;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace RoyalApps.Areas.api.Receptionist;

/// <summary>
/// Outbound SMS boundary for receptionist notifications. Tests can inject a fake
/// implementation so no Twilio network request is made.
/// </summary>
public interface IReceptionistSmsSender
{
    void Send(string accountSid, string authToken, string to, string from, string body);
}

/// <summary>Production Twilio SDK implementation.</summary>
public sealed class TwilioReceptionistSmsSender : IReceptionistSmsSender
{
    public void Send(string accountSid, string authToken, string to, string from, string body)
    {
        if (string.IsNullOrWhiteSpace(accountSid) || string.IsNullOrWhiteSpace(authToken))
            throw new ArgumentException("Twilio credentials are required.");
        if (string.IsNullOrWhiteSpace(to) || string.IsNullOrWhiteSpace(from))
            throw new ArgumentException("Twilio destination and sender numbers are required.");

        TwilioClient.Init(accountSid, authToken);
        MessageResource.Create(
            to: new PhoneNumber(to),
            from: new PhoneNumber(from),
            body: body);
    }
}
