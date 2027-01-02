using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Infrastructure.Auth;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Infrastructure.Localization;
using RoyalApps.Infrastructure.Notifications;
using RoyalApps.Infrastructure.SharePoint;
using RoyalApps.Repositories;

// An isolated ECS task can validate the actual live Stripe identity before deployment.
// Do not start hosted services, open listeners, mutate Stripe/CRM or print credentials.
var verifyStripeOnly = args.Length == 1 && args[0] == "--verify-mobile-stripe";
var builder = WebApplication.CreateBuilder(verifyStripeOnly ? Array.Empty<string>() : args);
if (verifyStripeOnly)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        await StripeAccountGuard.ValidateAsync(builder.Configuration, timeout.Token);
        Console.WriteLine("MOBILE_STRIPE_LIVE_ACCOUNT_VERIFIED");
        Environment.ExitCode = 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"MOBILE_STRIPE_LIVE_ACCOUNT_VERIFICATION_FAILED ({ex.GetType().Name})");
        Environment.ExitCode = 1;
    }
    return;
}

// Core services
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<ILocalizationService, LocalizationService>();
builder.Services.AddSingleton<ICrmClientFactory, CrmClientFactory>();
builder.Services.AddScoped<ILegacyIdentityService, LegacyIdentityService>();
builder.Services.AddSingleton<IOAuthTokenService, OAuthTokenService>();
builder.Services.AddScoped<IHomeAccountLookupRepository, HomeAccountLookupRepository>();
builder.Services.AddScoped<IUserDetailsRepository, UserDetailsRepository>();
builder.Services.AddScoped<INotificationsRepository, NotificationsRepository>();
builder.Services.AddScoped<ICampaignNotificationsRepository, CampaignNotificationsRepository>();
builder.Services.AddHttpClient("apns");
builder.Services.AddSingleton<INotificationPushDispatcher, NotificationPushDispatcher>();
builder.Services.AddSingleton<DataverseNotificationSchemaProvisioner>();
builder.Services.AddHostedService<DataverseNotificationSchemaHostedService>();
builder.Services.AddHostedService<NotificationProviderConfigurationHostedService>();
builder.Services.AddScoped<IDictionariesRepository, DictionariesRepository>();
builder.Services.AddScoped<IRegisterRepository, RegisterRepository>();
builder.Services.AddScoped<IAccountRepository, AccountRepository>();
builder.Services.AddScoped<IPresupuestoArchiveRepository, PresupuestoArchiveRepository>();
builder.Services.AddScoped<IContactDocumentService, ContactDocumentService>();
builder.Services.AddScoped<IClientOrderRepository, ClientOrderRepository>();
builder.Services.AddScoped<IServiceRepository, ServiceRepository>();
builder.Services.AddScoped<IProviderOrderRepository, ProviderOrderRepository>();
builder.Services.AddScoped<IFinanceRepository, FinanceRepository>();
builder.Services.AddScoped<IPaymentRepository, PaymentRepository>();
builder.Services.AddScoped<AcceptancePayments>();
builder.Services.AddScoped<ICheckoutRepository, CheckoutRepository>();
builder.Services.AddScoped<ICommunityRepository, CommunityRepository>();
builder.Services.AddScoped<IRealEstateRepository, RealEstateRepository>();

// Controllers + exact legacy Newtonsoft.Json camelCase contract + global Api-Key filter
builder.Services
    .AddControllers(options =>
    {
        options.Filters.Add<ApiKeyAuthorizeFilter>();
    })
    .AddNewtonsoftJson(options =>
    {
        options.SerializerSettings.ContractResolver = new CamelCasePropertyNamesContractResolver();
        options.SerializerSettings.PreserveReferencesHandling = PreserveReferencesHandling.None;
    });

// Bearer JWT authentication compatible with /Token endpoint
var tempTokenService = new OAuthTokenService(builder.Configuration);
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = tempTokenService.Issuer,
            ValidateAudience = true,
            ValidAudience = tempTokenService.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = tempTokenService.GetSigningKey(),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2)
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Forwarded headers for existing AWS load balancer
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var app = builder.Build();

app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    await next();
    if (!context.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase))
    {
        var log = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("HttpAudit");
        log.LogInformation("HTTP {Method} {Path} -> {StatusCode} (ContentLength={Len})",
            context.Request.Method, context.Request.Path, context.Response.StatusCode, context.Response.ContentLength);
    }
});
app.UseWebSockets();
app.Map("/Areas/api/Receptionist/TwilioMediaStreamHandler.ashx", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    var bridge = new RoyalApps.Areas.api.Receptionist.GeminiTwilioBridge(ws);
    await bridge.RunAsync();
});
app.MapControllers();

app.Run();

public partial class Program { }

