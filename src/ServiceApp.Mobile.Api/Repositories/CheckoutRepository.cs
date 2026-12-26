using Braintree;
using Microsoft.Extensions.Configuration;
using RoyalApps.Areas.API.Models;

namespace RoyalApps.Repositories;

public interface ICheckoutRepository
{
    Task<string> GenerateClientTokenAsync(string customerId = null);
    Task<object> CreateTransactionAsync(BraintreePaymentRequest request);
}

public class CheckoutRepository : ICheckoutRepository
{
    private readonly IConfiguration _configuration;

    public CheckoutRepository(IConfiguration configuration) => _configuration = configuration;

    private BraintreeGateway CreateGateway()
    {
        var merchantId = _configuration["AppSettings:BraintreeMerchantId"];
        var publicKey = _configuration["AppSettings:BraintreePublicKey"];
        var privateKey = _configuration["AppSettings:BraintreePrivateKey"];
        var envName = _configuration["AppSettings:BraintreeEnvironment"] ?? "Sandbox";
        var env = string.Equals(envName, "Production", StringComparison.OrdinalIgnoreCase)
            ? Braintree.Environment.PRODUCTION
            : Braintree.Environment.SANDBOX;

        if (string.IsNullOrWhiteSpace(merchantId) || merchantId.Contains("REPLACE_ON_SERVER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Braintree credentials are not configured.");

        return new BraintreeGateway(env, merchantId, publicKey, privateKey);
    }

    public async Task<string> GenerateClientTokenAsync(string customerId = null)
    {
        var gateway = CreateGateway();
        var req = string.IsNullOrWhiteSpace(customerId)
            ? new ClientTokenRequest()
            : new ClientTokenRequest { CustomerId = customerId };
        return await gateway.ClientToken.GenerateAsync(req);
    }

    public async Task<object> CreateTransactionAsync(BraintreePaymentRequest request)
    {
        var gateway = CreateGateway();
        var result = await gateway.Transaction.SaleAsync(new TransactionRequest
        {
            Amount = request.Amount,
            PaymentMethodNonce = request.Nonce,
            CustomerId = request.CustomerId,
            Options = new TransactionOptionsRequest { SubmitForSettlement = true }
        });

        return new
        {
            isSuccess = result.IsSuccess(),
            transactionId = result.Target?.Id,
            message = result.Message
        };
    }
}
