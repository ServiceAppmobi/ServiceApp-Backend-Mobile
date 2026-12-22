using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using RoyalApps.Areas.api.Filters;
using RoyalApps.Infrastructure.Auth;
using RoyalApps.Infrastructure.Background;
using RoyalApps.Infrastructure.Crm;
using RoyalApps.Infrastructure.Identity;
using RoyalApps.Infrastructure.Localization;
using RoyalApps.Infrastructure.Notifications;
using RoyalApps.Repositories;

var builder = WebApplication.CreateBuilder(args);

// Core services
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient("SharePointGraph");
builder.Services.AddScoped<IPresupuestoArchiveRepository, PresupuestoArchiveRepository>();
builder.Services.AddSingleton<ILocalizationService, LocalizationService>();
builder.Services.AddSingleton<ICrmClientFactory, CrmClientFactory>();
builder.Services.AddScoped<ILegacyIdentityService, LegacyIdentityService>();
builder.Services.AddSingleton<IOAuthTokenService, OAuthTokenService>();
builder.Services.AddScoped<IHomeAccountLookupRepository, HomeAccountLookupRepository>();
builder.Services.AddScoped<IUserDetailsRepository, UserDetailsRepository>();
builder.Services.AddScoped<INotificationsRepository, NotificationsRepository>();
builder.Services.AddSingleton<IPushNotificationAdapter, PushNotificationAdapter>();
builder.Services.AddSingleton<RoyalApps.Areas.api.Receptionist.IReceptionistSmsSender, RoyalApps.Areas.api.Receptionist.TwilioReceptionistSmsSender>();
builder.Services.AddHttpClient<RoyalApps.Areas.api.Receptionist.ITwilioCallControl, RoyalApps.Areas.api.Receptionist.TwilioCallControl>();
builder.Services.AddSingleton<RoyalApps.Areas.api.Receptionist.IGeminiLiveSocketFactory, RoyalApps.Areas.api.Receptionist.GeminiLiveSocketFactory>();
builder.Services.AddHostedService<ReceptionistDeprovisioningWorker>();
builder.Services.AddScoped<IDictionariesRepository, DictionariesRepository>();
builder.Services.AddScoped<IRegisterRepository, RegisterRepository>();
builder.Services.AddScoped<IAccountRepository, AccountRepository>();
builder.Services.AddScoped<IClientOrderRepository, ClientOrderRepository>();
builder.Services.AddScoped<IServiceRepository, ServiceRepository>();
builder.Services.AddScoped<IProviderOrderRepository, ProviderOrderRepository>();
builder.Services.AddScoped<IFinanceRepository, FinanceRepository>();
builder.Services.AddScoped<IPaymentRepository, PaymentRepository>();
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

// Forwarded headers for the AWS Application Load Balancer.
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

// Public, dependency-free liveness endpoint for ECS/ALB target health checks.
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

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
    var smsSender = context.RequestServices.GetRequiredService<RoyalApps.Areas.api.Receptionist.IReceptionistSmsSender>();
    var twilioCallControl = context.RequestServices.GetRequiredService<RoyalApps.Areas.api.Receptionist.ITwilioCallControl>();
    var geminiSocketFactory = context.RequestServices.GetRequiredService<RoyalApps.Areas.api.Receptionist.IGeminiLiveSocketFactory>();
    var bridge = new RoyalApps.Areas.api.Receptionist.GeminiTwilioBridge(ws, smsSender, twilioCallControl, geminiSocketFactory);
    await bridge.RunAsync();
});
app.MapControllers();

app.Run();

public partial class Program { }
