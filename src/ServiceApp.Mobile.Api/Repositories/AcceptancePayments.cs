using System.Globalization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using RoyalApps.Infrastructure.Crm;
using Stripe;

namespace RoyalApps.Repositories;

// All monetary values are read from a Stripe Price controlled by the server.
// A CRM reservation is not an acceptance; only fulfillment can set those flags.
public sealed class AcceptancePayments
{
    private readonly ICrmClientFactory _crm;
    private readonly IAccountRepository _accounts;
    private readonly IConfiguration _configuration;
    private readonly IPaymentRepository _payments;
    public AcceptancePayments(ICrmClientFactory crm, IAccountRepository accounts, IConfiguration configuration, IPaymentRepository payments)
        => (_crm, _accounts, _configuration, _payments) = (crm, accounts, configuration, payments);

    private StripeClient Client() => new(_configuration["AppSettings:StripeSecretKey"] ?? _configuration["Stripe:SecretKey"]
        ?? throw new InvalidOperationException("Stripe credentials are missing."));
    private static bool Flag(Entity e, string field) => e.GetAttributeValue<bool?>(field) == true;
    private static Guid? Ref(Entity e, string field) => e.GetAttributeValue<EntityReference>(field)?.Id;
    private static readonly ColumnSet OrderColumns = new("statuscode", "new_panstwo", "new_firmaprzyjmujacazlecenie", "new_rozpoczeta_platnosc", "new_potwierdzenieprzyjeciazlecenia", "new_oplacone", "versionnumber");
    private sealed record State(IOrganizationService Crm, Entity Order, Entity Offer, Guid AccountId, Guid ContactId, string Country, bool FeeRequired, bool Accepted);

    private State Read(Guid contactId, Guid orderId)
    {
        var crm = _crm.CreateOrganizationService();
        // The primary provider contact is the same billing identity used by the
        // pending-orders repository. Do not let a second login pay for this account.
        var accounts = new QueryExpression("account") { ColumnSet = new ColumnSet(false), TopCount = 2 };
        accounts.Criteria.AddCondition("primarycontactid", ConditionOperator.Equal, contactId);
        var candidates = crm.RetrieveMultiple(accounts).Entities;
        if (candidates.Count != 1) throw new PaymentConflict("Provider billing account could not be resolved uniquely.");
        var accountId = candidates[0].Id;
        var order = crm.Retrieve("new_zlecenieuslugi", orderId, OrderColumns);
        var offers = new QueryExpression("new_z") { ColumnSet = new ColumnSet("statuscode", "new_potwierdzenieprzyjecia"), TopCount = 2 };
        offers.Criteria.AddCondition("new_informacjawysanado", ConditionOperator.Equal, accountId);
        offers.Criteria.AddCondition("new_informacjawysanadofirmid", ConditionOperator.Equal, orderId);
        var rows = crm.RetrieveMultiple(offers).Entities;
        if (rows.Count != 1) throw new PaymentConflict("This service request is not uniquely assigned to this provider.");
        var offer = rows[0];
        var assigned = Ref(order, "new_firmaprzyjmujacazlecenie");
        if (assigned.HasValue && assigned != accountId) throw new PaymentConflict("Another provider has reserved or accepted this request.");
        var country = order.GetAttributeValue<EntityReference>("new_panstwo") ?? throw new PaymentConflict("Order country is missing.");
        var countryRow = crm.Retrieve("new_panstwo", country.Id, new ColumnSet("new_name", "new_servicefee"));
        var countryName = country.Name ?? countryRow.GetAttributeValue<string>("new_name");
        var contact = crm.Retrieve("contact", contactId, new ColumnSet("new_oplatazaprzyjeciezlecenia"));
        // An unknown fee policy is not a waiver. Use the existing explicit CRM rules.
        var contactFee = contact.GetAttributeValue<bool?>("new_oplatazaprzyjeciezlecenia");
        var countryFee = countryRow.GetAttributeValue<bool?>("new_servicefee");
        if (!contactFee.HasValue || !countryFee.HasValue) throw new PaymentConflict("Acceptance fee policy is missing.");
        var feeRequired = contactFee.Value && countryFee.Value;
        var accepted = assigned == accountId && Flag(order, "new_potwierdzenieprzyjeciazlecenia")
            && (!feeRequired || Flag(order, "new_oplacone"));
        if (assigned == accountId && Flag(order,"new_potwierdzenieprzyjeciazlecenia") && feeRequired && !Flag(order,"new_oplacone"))
            throw new PaymentConflict("Legacy acceptance requires payment reconciliation before another charge.");
        if (!accepted && (order.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1 || offer.GetAttributeValue<OptionSetValue>("statuscode")?.Value != 1))
            throw new PaymentConflict("This service request is no longer available.");
        if (string.IsNullOrWhiteSpace(countryName)) throw new PaymentConflict("Order country name is missing.");
        return new State(crm, order, offer, accountId, contactId, countryName, feeRequired, accepted);
    }

    private static UpdateRequest CompareAndSet(State state, Entity update)
    {
        update.RowVersion = state.Order.RowVersion ?? state.Order.GetAttributeValue<long?>("versionnumber")?.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(update.RowVersion)) throw new InvalidOperationException("CRM order version is missing.");
        return new UpdateRequest { Target = update, ConcurrencyBehavior = ConcurrencyBehavior.IfRowVersionMatches };
    }

    private static void Reserve(State state)
    {
        if (Flag(state.Order, "new_rozpoczeta_platnosc") && Ref(state.Order, "new_firmaprzyjmujacazlecenie") == state.AccountId) return;
        state.Crm.Execute(CompareAndSet(state, new Entity(state.Order.LogicalName, state.Order.Id)
        {
            ["new_firmaprzyjmujacazlecenie"] = new EntityReference("account", state.AccountId),
            ["new_rozpoczeta_platnosc"] = true,
            ["new_potwierdzenieprzyjeciazlecenia"] = false
        }));
    }

    private static void Complete(State state, bool paid)
    {
        if (state.Accepted) return;
        if (state.FeeRequired && !paid) throw new PaymentConflict("Payment must be verified before acceptance.");
        var update = new Entity(state.Order.LogicalName, state.Order.Id)
        {
            ["new_firmaprzyjmujacazlecenie"] = new EntityReference("account", state.AccountId),
            ["new_rozpoczeta_platnosc"] = false,
            ["new_potwierdzenieprzyjeciazlecenia"] = true,
            ["new_oplacone"] = paid
        };
        var requests = new OrganizationRequestCollection { CompareAndSet(state, update), new UpdateRequest { Target = new Entity("new_z", state.Offer.Id) { ["new_potwierdzenieprzyjecia"] = true } } };
        var others = new QueryExpression("new_z") { ColumnSet = new ColumnSet(false) };
        others.Criteria.AddCondition("new_informacjawysanadofirmid", ConditionOperator.Equal, state.Order.Id);
        others.Criteria.AddCondition("new_informacjawysanado", ConditionOperator.NotEqual, state.AccountId);
        others.Criteria.AddCondition("statuscode", ConditionOperator.Equal, 1);
        foreach (var other in state.Crm.RetrieveMultiple(others).Entities)
            requests.Add(new UpdateRequest { Target = new Entity("new_z", other.Id) { ["statuscode"] = new OptionSetValue(100000000) } });
        state.Crm.Execute(new ExecuteTransactionRequest { Requests = requests, ReturnResponses = false });
    }

    private static void Release(State state)
    {
        if (state.Accepted || !Flag(state.Order,"new_rozpoczeta_platnosc")) return;
        state.Crm.Execute(CompareAndSet(state, new Entity(state.Order.LogicalName, state.Order.Id)
        {
            ["new_firmaprzyjmujacazlecenie"] = null,
            ["new_rozpoczeta_platnosc"] = false,
            ["new_potwierdzenieprzyjeciazlecenia"] = false
        }));
    }

    private async Task<Price> FindPrice(string country, CancellationToken ct)
    {
        var client = Client();
        var products = new List<Product>();
        await foreach (var p in new ProductService(client).ListAutoPagingAsync(new ProductListOptions { Active = true, Limit = 100 }, cancellationToken: ct))
            if (string.Equals(p.Description, "Acceptance of an Service Request", StringComparison.OrdinalIgnoreCase) && string.Equals(p.UnitLabel, country, StringComparison.OrdinalIgnoreCase)) products.Add(p);
        if (products.Count != 1) throw new PaymentConflict("No unique active Stripe acceptance product for this country.");
        var product = products[0];
        var prices = new List<Price>();
        await foreach (var price in new PriceService(client).ListAutoPagingAsync(new PriceListOptions { Product = product.Id, Active = true, Limit = 100 }, cancellationToken: ct))
            if (price.Type == "one_time" && price.UnitAmount > 0) prices.Add(price);
        var selected = prices.FirstOrDefault(p => p.Id == product.DefaultPriceId) ?? (prices.Count == 1 ? prices[0] : null);
        return selected ?? throw new PaymentConflict("No unique active Stripe acceptance price for this country.");
    }

    public static bool Matches(PaymentIntent intent, string customer, Guid contact, Guid order) =>
        intent != null && !string.IsNullOrEmpty(customer) && intent.CustomerId == customer && intent.Metadata != null
        && intent.Metadata.GetValueOrDefault("purpose") == "service_request_acceptance"
        && intent.Metadata.GetValueOrDefault("provider_id") == contact.ToString("D")
        && intent.Metadata.GetValueOrDefault("order_id") == order.ToString("D");

    public static bool Captured(PaymentIntent intent, long amount, string currency) =>
        intent != null && amount > 0 && intent.Status == "succeeded" && intent.Amount == amount
        && intent.AmountReceived == amount && string.Equals(intent.Currency, currency, StringComparison.OrdinalIgnoreCase);

    private async Task<bool> IsPaid(State state, PaymentIntent intent, string customer, CancellationToken ct)
    {
        if (!Matches(intent, customer, state.ContactId, state.Order.Id)) throw new PaymentConflict("Payment does not belong to this order and provider.");
        if (intent.Status != "succeeded") return false;
        // Price IDs are immutable snapshots. A later catalogue update must not
        // invalidate a legitimate charge already made against the quoted price.
        var priceId = intent.Metadata.GetValueOrDefault("price_id");
        if (string.IsNullOrWhiteSpace(priceId)) throw new PaymentConflict("Acceptance payment has no server quote.");
        var price = await new PriceService(Client()).GetAsync(priceId, cancellationToken: ct);
        var product = await new ProductService(Client()).GetAsync(price.ProductId, cancellationToken: ct);
        if (price.Type != "one_time" || !string.Equals(product.Description,"Acceptance of an Service Request",StringComparison.OrdinalIgnoreCase)
            || !string.Equals(product.UnitLabel,state.Country,StringComparison.OrdinalIgnoreCase)
            || !Captured(intent, price.UnitAmount ?? 0, price.Currency))
            throw new PaymentConflict("Payment amount, currency or catalogue product did not match the service request.");
        return true;
    }

    private async Task<List<PaymentIntent>> Related(State state, string customer, CancellationToken ct)
    {
        var list = new List<PaymentIntent>();
        await foreach (var intent in new PaymentIntentService(Client()).ListAutoPagingAsync(new PaymentIntentListOptions { Customer = customer, Limit = 100 }, cancellationToken: ct))
            if (Matches(intent, customer, state.ContactId, state.Order.Id)) list.Add(intent);
        return list;
    }

    private static object Accepted(Guid order, bool paid) => new { orderId = order, accepted = true, paid, status = "accepted", paymentRequired = false };
    private static string Publishable(IConfiguration config) => (config["AppSettings:Stripe_Publishable_Key"] ?? config["AppSettings:StripePublishableKey"] ?? config["Stripe:PublishableKey"] ?? config["Stripe_Publishable_Key"] ?? config["StripePublishableKey"] ?? Environment.GetEnvironmentVariable("STRIPE_PUBLISHABLE_KEY"))?.Trim();

    public async Task<object> Checkout(Guid contactId, Guid orderId, CancellationToken ct)
    {
        await StripeAccountGuard.ValidateAsync(_configuration, ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(_configuration, "acceptance:" + orderId.ToString("D"), ct);
        var state = Read(contactId, orderId);
        if (state.Accepted) return Accepted(orderId, Flag(state.Order,"new_oplacone"));
        if (!state.FeeRequired && !Flag(state.Order,"new_rozpoczeta_platnosc")) { Complete(state, false); return Accepted(orderId, false); }
        var key = Publishable(_configuration);
        if (string.IsNullOrWhiteSpace(key) || !(key.StartsWith("pk_live_") || key.StartsWith("pk_test_"))) throw new InvalidOperationException("Stripe publishable key is missing.");
        var customer = await _accounts.AddUserToStripeAsync(contactId, ct);
        if (string.IsNullOrWhiteSpace(customer)) throw new InvalidOperationException("Stripe customer missing.");
        var all = await Related(state, customer, ct);
        var active = all.Where(p => p.Status != "canceled").ToList();
        if (active.Count > 1) throw new PaymentConflict("Multiple acceptance payments require reconciliation.");
        var intent = active.SingleOrDefault();
        if (intent != null && await IsPaid(state, intent, customer, ct)) { Complete(state, true); return Accepted(orderId, true); }
        if (intent == null)
        {
            var price = await FindPrice(state.Country, ct);
            Reserve(state);
            // Reuse the same attempt across network retries. A new attempt is only
            // allowed once the previous Stripe intent has been canceled.
            var prior = all.OrderByDescending(p => p.Created).ThenByDescending(p => p.Id).FirstOrDefault();
            intent = await new PaymentIntentService(Client()).CreateAsync(new PaymentIntentCreateOptions
            {
                Customer = customer, Amount = price.UnitAmount, Currency = price.Currency,
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions { Enabled = true },
                Metadata = new Dictionary<string,string> { ["purpose"]="service_request_acceptance", ["provider_id"]=contactId.ToString("D"), ["order_id"]=orderId.ToString("D"), ["price_id"]=price.Id, ["country"]=state.Country }
            }, new RequestOptions { IdempotencyKey = $"mobile-acceptance:{orderId:D}:{contactId:D}:{prior?.Id ?? "initial"}" }, ct);
        }
        else Reserve(state);
        var ephemeral = string.Empty;
        try { ephemeral = await _payments.CreateEphemeralKeyAsync(customer, ct); } catch (StripeException) { }
        return new { orderId, accepted = false, paid = false, status = "pending_payment", paymentRequired = true, acceptanceId = intent.Id, paymentIntentId = intent.Id, clientSecret = intent.ClientSecret, publishableKey = key, currency = intent.Currency.ToUpperInvariant(), totalAmountMinor = intent.Amount, customerId = customer, ephemeralKeySecret = ephemeral, customer = new { id = customer, ephemeralKeySecret = ephemeral } };
    }

    public async Task<AcceptanceVerification> Verify(Guid contactId, Guid orderId, string intentId, CancellationToken ct)
    {
        await StripeAccountGuard.ValidateAsync(_configuration, ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(_configuration, "acceptance:" + orderId.ToString("D"), ct);
        var state = Read(contactId, orderId);
        if (state.Accepted) return new AcceptanceVerification(true, Flag(state.Order,"new_oplacone"));
        if (string.IsNullOrWhiteSpace(intentId)) throw new PaymentConflict("Acceptance payment ID is required.");
        var customer = await _accounts.AddUserToStripeAsync(contactId, ct);
        var intent = await _payments.GetPaymentIntentAsync(intentId, ct);
        if (!await IsPaid(state, intent, customer, ct)) return new AcceptanceVerification(false, false);
        Complete(state, true);
        return new AcceptanceVerification(true, true);
    }

    public async Task<object> Cancel(Guid contactId, Guid orderId, string intentId, CancellationToken ct)
    {
        await StripeAccountGuard.ValidateAsync(_configuration, ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(_configuration, "acceptance:" + orderId.ToString("D"), ct);
        var state = Read(contactId, orderId);
        if (state.Accepted) return Accepted(orderId, Flag(state.Order,"new_oplacone"));
        var customer = await _accounts.AddUserToStripeAsync(contactId, ct);
        var service = new PaymentIntentService(Client());
        var intent = await service.GetAsync(intentId, cancellationToken: ct);
        if (!Matches(intent, customer, contactId, orderId)) throw new PaymentConflict("Payment does not belong to this order and provider.");
        if (await IsPaid(state, intent, customer, ct)) { Complete(state, true); return Accepted(orderId, true); }
        if (intent.Status != "canceled") intent = await service.CancelAsync(intent.Id, cancellationToken: ct);
        if (intent.Status != "canceled") throw new PaymentConflict("Stripe did not confirm cancellation.");
        var related = await Related(state, customer, ct);
        if (related.Any(p => p.Id != intent.Id && p.Status != "canceled")) throw new PaymentConflict("Another payment is still in progress.");
        Release(state);
        return new { status = "canceled", paid = false, accepted = false, orderId };
    }

    public async Task<object> Pix(Guid contactId, Guid orderId, string intentId, string payerName, string payerEmail, CancellationToken ct)
    {
        await StripeAccountGuard.ValidateAsync(_configuration, ct);
        await using var gate = await PaymentOperationLock.AcquireAsync(_configuration, "acceptance:" + orderId.ToString("D"), ct);
        var state = Read(contactId, orderId);
        var customer = await _accounts.AddUserToStripeAsync(contactId, ct);
        var service = new PaymentIntentService(Client());
        var intent = await service.GetAsync(intentId, cancellationToken: ct);
        if (!Matches(intent, customer, contactId, orderId) || intent.Currency != "brl") throw new PaymentConflict("PIX requires this order's BRL payment.");
        if (await IsPaid(state, intent, customer, ct)) { Complete(state, true); return Accepted(orderId, true); }
        // Confirm the SAME intent as the card checkout. Never issue two payable intents.
        if (intent.Status == "requires_payment_method")
        {
            var options = new PaymentIntentConfirmOptions();
            options.AddExtraParam("payment_method_data[type]", "pix");
            options.AddExtraParam("payment_method_data[billing_details][name]", payerName);
            options.AddExtraParam("payment_method_data[billing_details][email]", payerEmail);
            options.AddExtraParam("return_url", "https://api.serviceapp.mobi/health");
            intent = await service.ConfirmAsync(intentId, options, new RequestOptions { IdempotencyKey = $"mobile-acceptance-pix:{intentId}" }, ct);
        }
        if (await IsPaid(state, intent, customer, ct)) { Complete(state, true); return Accepted(orderId, true); }
        var qr = intent.RawJObject?["next_action"]?["pix_display_qr_code"];
        var pixCode = qr?["data"]?.ToString();
        if (string.IsNullOrWhiteSpace(pixCode)) throw new PaymentConflict("Stripe did not return a PIX code; do not make a second payment.");
        return new { status = intent.Status, accepted = false, paid = false, orderId, acceptanceId = intent.Id, paymentIntentId = intent.Id, pixCode, qrImageUrl = qr?["image_url_png"]?.ToString(), currency = "BRL", totalAmountMinor = intent.Amount };
    }
}

public sealed class PaymentConflict(string message) : Exception(message) { }

public sealed record AcceptanceVerification(bool Accepted, bool Paid);
