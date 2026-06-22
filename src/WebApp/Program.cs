using eShop.WebApp.Components;
using eShop.ServiceDefaults;
using eShop.WebApp.PayPal;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// Session is used to persist the PayPal order id between the time an order is
// created in /paypal/pay and when the shopper is redirected back to checkout.
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
});

// PayPal Server SDK client used by the checkout endpoints (UC1: create order + authorize). The SDK owns
// OAuth token acquisition/refresh, retries and typed (de)serialization; credentials come from configuration
// (user-secrets in development), never hardcoded. The SDK targets the PayPal Sandbox environment — the only
// environment it models and the mandated target for all development and testing.
var payPalConfig = builder.Configuration.GetSection("PayPal");
PayPalEnvironmentGuard.EnsureSandbox(payPalConfig["Environment"]);

builder.Services.AddPayPalServerSdkClient(options =>
{
    options.Environment = ServerEnvironment.Sandbox;
    options.Oauth2 = new OAuth2ClientCredentials
    {
        ClientId = payPalConfig["ClientId"] ?? string.Empty,
        ClientSecret = payPalConfig["ClientSecret"] ?? string.Empty,
    };
});

builder.AddApplicationServices();

var app = builder.Build();

app.MapDefaultEndpoints();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseAntiforgery();

app.UseHttpsRedirection();

app.UseStaticFiles();

app.UseSession();

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

// PayPal OAuth endpoints (Log in with PayPal)
app.MapPayPalEndpoints();

app.MapForwarder("/product-images/{id}", "https+http://catalog-api", "/api/catalog/items/{id}/pic");

app.Run();
