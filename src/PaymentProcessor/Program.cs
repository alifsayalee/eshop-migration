using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.AddRabbitMqEventBus("EventBus")
    .AddSubscription<OrderStatusChangedToStockConfirmedIntegrationEvent, OrderStatusChangedToStockConfirmedIntegrationEventHandler>()
    .AddSubscription<OrderStockRejectedIntegrationEvent, OrderStockRejectedIntegrationEventHandler>()
    .AddSubscription<OrderStatusChangedToCancelledIntegrationEvent, OrderStatusChangedToCancelledIntegrationEventHandler>();

builder.Services.AddOptions<PaymentOptions>()
    .BindConfiguration(nameof(PaymentOptions));

// HTTP client used to query Ordering.API for order totals before invoking PayPal.
// Use service discovery so this works in containerized and cloud environments.
builder.Services.AddHttpClient<IOrderingApiClient, OrderingApiClient>(client =>
    {
        client.BaseAddress = new Uri("https+http://ordering-api");
    })
    .AddClientCredentialsToken("ServiceAuth");

// PayPal Server SDK client. The SDK owns OAuth token acquisition/refresh, retries, per-attempt timeouts
// and typed (de)serialization; credentials come from configuration (user-secrets in development), never
// hardcoded. The SDK targets the PayPal Sandbox environment — the only environment it models — which is the
// mandated target for all development and testing.
var paymentConfig = builder.Configuration.GetSection(nameof(PaymentOptions));
PayPalEnvironmentGuard.EnsureSandbox(paymentConfig["PayPalEnvironment"]);

builder.Services.AddPayPalServerSdkClient(options =>
{
    options.Environment = ServerEnvironment.Sandbox;
    options.Oauth2 = new OAuth2ClientCredentials
    {
        ClientId = paymentConfig["PayPalClientId"] ?? string.Empty,
        ClientSecret = paymentConfig["PayPalClientSecret"] ?? string.Empty,
    };
});

builder.Services.AddScoped<IPaymentService, PayPalPaymentService>();

var app = builder.Build();

app.MapDefaultEndpoints();

await app.RunAsync();
