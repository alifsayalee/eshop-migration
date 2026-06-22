using System.Globalization;
using System.Security.Claims;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace eShop.WebApp.PayPal;

// Checkout-side PayPal integration (UC1), implemented against the PayPal Server SDK
// (PayPalServerSdkClient). At checkout we create a PayPal order with AUTHORIZE intent, the shopper approves
// at PayPal, and on return we authorize the payment — placing a hold on the funds without capturing them.
// The SDK owns OAuth token acquisition/refresh, retries and typed (de)serialization; this file owns the
// redirect/approval orchestration and session correlation.
public static class PayPalEndpoints
{
    public static void MapPayPalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/paypal/pay", CreateOrderAndRedirectAsync);
        app.MapGet("/paypal/return", AuthorizeOrderAsync);
        app.MapGet("/paypal/cancel", CancelAsync);
    }

    // UC1 step 1: create a PayPal order with AUTHORIZE intent and redirect the shopper to PayPal.
    private static async Task<IResult> CreateOrderAndRedirectAsync(
        HttpContext httpContext,
        IConfiguration configuration,
        PayPalServerSdkClient payPalClient,
        BasketPricingService basketPricingService,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("PayPalCreateOrder");
        var total = await basketPricingService.GetBasketTotalAsync(httpContext.RequestAborted);
        if (total <= 0)
        {
            return Results.BadRequest("Basket is empty.");
        }

        // E2E test mode: bypass real PayPal API and go straight to /paypal/return.
        if (configuration.GetValue<bool>("PayPal:E2ETestMode"))
        {
            logger.LogInformation("E2E test mode: skipping PayPal order creation.");
            var fakeOrderId = "e2e-test-" + Guid.NewGuid().ToString("N");
            httpContext.Session.SetString(PayPalSessionKeys.OrderId, fakeOrderId);
            return Results.Redirect("/paypal/return?token=" + Uri.EscapeDataString(fakeOrderId));
        }

        var returnUrl = configuration["PayPal:RedirectUri"];
        var cancelUrl = configuration["PayPal:CancelUrl"];
        var currency = configuration["PayPal:CurrencyCode"] ?? "USD";

        if (!IsPayPalConfigured(configuration) ||
            string.IsNullOrWhiteSpace(returnUrl) || string.IsNullOrWhiteSpace(cancelUrl))
        {
            return Results.BadRequest("PayPal is not configured.");
        }

        // Create order with AUTHORIZE intent — funds are held, not taken, until capture at stock-confirmed.
        // UC1/§3.3: the amount is eShop's single item total in the configured currency (no separate tax/shipping
        // lines), and the shipping address eShop collected is passed through so the shopper sees consistent details.
        var body = new OrderRequest
        {
            Intent = CheckoutPaymentIntent.Authorize,
            PurchaseUnits = new[]
            {
                new PurchaseUnitRequest
                {
                    Amount = new AmountWithBreakdown
                    {
                        CurrencyCode = currency,
                        Value = total.ToString("F2", CultureInfo.InvariantCulture),
                    },
                    Shipping = BuildShippingFromClaims(httpContext.User),
                },
            },
            ApplicationContext = new OrderApplicationContext
            {
                ReturnUrl = returnUrl,
                CancelUrl = cancelUrl,
            },
        };

        Order order;
        try
        {
            order = await payPalClient.Orders.CreateOrder(null, null, null, null, null, body, ct: httpContext.RequestAborted);
        }
        catch (SdkException<CreateOrderError> ex)
        {
            logger.LogError("Error during PayPal create order: {Detail}",
                DescribeError(ex.Error.TryGetError(out var e), e, ex.Error));
            return Results.Problem("Unable to start PayPal payment.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating PayPal order.");
            return Results.Problem("Unable to start PayPal payment.");
        }

        if (string.IsNullOrWhiteSpace(order.Id))
        {
            logger.LogError("Invalid PayPal order response: missing order id.");
            return Results.Problem("Unable to start PayPal payment.");
        }

        // Store the order id in session; validated when the shopper returns from PayPal.
        httpContext.Session.SetString(PayPalSessionKeys.OrderId, order.Id);

        var approveLink = order.Links?.FirstOrDefault(l => string.Equals(l.Rel, "approve", StringComparison.OrdinalIgnoreCase))?.Href;
        if (string.IsNullOrWhiteSpace(approveLink))
        {
            logger.LogError("No approval link in PayPal order response.");
            return Results.Problem("Unable to start PayPal payment.");
        }

        return Results.Redirect(approveLink);
    }

    // UC1 step 2: shopper returns from PayPal having approved the payment.
    // We authorize here to place the fund hold, then redirect to checkout.
    private static async Task<IResult> AuthorizeOrderAsync(
        HttpContext httpContext,
        IConfiguration configuration,
        PayPalServerSdkClient payPalClient,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("PayPalAuthorizeOrder");
        var orderId = httpContext.Request.Query["token"].ToString();
        if (string.IsNullOrWhiteSpace(orderId))
            return Results.BadRequest("Missing PayPal order token.");

        // Validate token against what we stored in session at order-creation time.
        var sessionOrderId = httpContext.Session.GetString(PayPalSessionKeys.OrderId);
        if (!string.Equals(orderId, sessionOrderId, StringComparison.Ordinal))
        {
            logger.LogWarning("PayPal return token does not match session. token={Token}", orderId);
            return Results.Redirect("/checkout?error=payment_mismatch");
        }

        // E2E test mode: skip real authorize call.
        if (configuration.GetValue<bool>("PayPal:E2ETestMode"))
        {
            var fakeAuthId = "e2e-auth-" + Guid.NewGuid().ToString("N");
            httpContext.Session.SetString(PayPalSessionKeys.AuthorizationId, fakeAuthId);
            logger.LogInformation("E2E test mode: fake authorization {AuthId} for order {OrderId}.", fakeAuthId, orderId);
            return Results.Redirect(
                $"/checkout?paid=1&paypalOrderId={Uri.EscapeDataString(orderId)}&paypalAuthorizationId={Uri.EscapeDataString(fakeAuthId)}");
        }

        if (!IsPayPalConfigured(configuration))
            return Results.Problem("PayPal is not configured.");

        OrderAuthorizeResponse authResponse;
        try
        {
            // Authorize the shopper-approved order — places the fund hold.
            // §3.2 idempotency: a stable request id ensures a retry of the same approved order never authorizes twice.
            // prefer=return=representation so the response carries the created authorization id we must persist.
            authResponse = await payPalClient.Orders.AuthorizeOrder(
                orderId, null, $"authorize-{orderId}", null, null, null,
                prefer: "return=representation", ct: httpContext.RequestAborted);
        }
        catch (SdkException<AuthorizeOrderError> ex)
        {
            logger.LogError("Error during PayPal authorize order {OrderId}: {Detail}",
                orderId, DescribeError(ex.Error.TryGetError(out var e), e, ex.Error));
            return Results.Redirect("/checkout?error=authorization_failed");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error authorizing PayPal order {OrderId}.", orderId);
            return Results.Redirect("/checkout?error=authorization_failed");
        }

        var authorizationId = authResponse.PurchaseUnits?
            .FirstOrDefault()?.Payments?.Authorizations?
            .FirstOrDefault()?.Id;

        if (string.IsNullOrWhiteSpace(authorizationId))
        {
            logger.LogError("No authorization ID in PayPal authorize response for order {OrderId}.", orderId);
            return Results.Redirect("/checkout?error=authorization_failed");
        }

        // Store authorization ID in session; validated in checkout before placing the order.
        httpContext.Session.SetString(PayPalSessionKeys.AuthorizationId, authorizationId);

        logger.LogInformation("PayPal order {OrderId} authorized. AuthorizationId={AuthId}", orderId, authorizationId);

        return Results.Redirect(
            $"/checkout?paid=1&paypalOrderId={Uri.EscapeDataString(orderId)}&paypalAuthorizationId={Uri.EscapeDataString(authorizationId)}");
    }

    // UC1 abort: shopper cancelled at PayPal — no authorization was placed.
    private static IResult CancelAsync() => Results.Redirect("/checkout");

    // ---- helpers ----

    private static bool IsPayPalConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["PayPal:ClientId"]) &&
        !string.IsNullOrWhiteSpace(configuration["PayPal:ClientSecret"]);

    // Builds a PayPal shipping object from the address claims eShop already collects.
    // Returns null (so the shipping block is omitted) when a valid 2-letter country
    // code can't be determined, since PayPal rejects an address without one.
    private static ShippingDetails? BuildShippingFromClaims(ClaimsPrincipal user)
    {
        string? Claim(string type) => user.Claims.FirstOrDefault(c => c.Type == type)?.Value;

        var street = Claim("address_street");
        var city = Claim("address_city");
        var state = Claim("address_state");
        var zip = Claim("address_zip_code");
        var countryCode = NormalizeCountryCode(Claim("address_country"));

        if (string.IsNullOrWhiteSpace(street) || string.IsNullOrWhiteSpace(countryCode))
        {
            return null;
        }

        var address = new Address
        {
            AddressLine1 = street,
            AdminArea2 = city ?? string.Empty,
            AdminArea1 = state ?? string.Empty,
            PostalCode = zip ?? string.Empty,
            CountryCode = countryCode,
        };

        var fullName = user.FindFirst("name")?.Value ?? user.Identity?.Name;
        return string.IsNullOrWhiteSpace(fullName)
            ? new ShippingDetails { Address = address }
            : new ShippingDetails { Name = new ShippingName { FullName = fullName }, Address = address };
    }

    // eShop stores country as free text (e.g. "U.S."); PayPal needs ISO 3166 alpha-2.
    private static string? NormalizeCountryCode(string? country)
    {
        if (string.IsNullOrWhiteSpace(country)) return null;
        var c = country.Trim();

        if (c.Length == 2 && c.All(char.IsLetter)) return c.ToUpperInvariant();

        var normalized = c.Replace(".", string.Empty).Replace(" ", string.Empty).ToUpperInvariant();
        return normalized switch
        {
            "US" or "USA" or "UNITEDSTATES" or "UNITEDSTATESOFAMERICA" => "US",
            "UK" or "GB" or "UNITEDKINGDOM" or "GREATBRITAIN" => "GB",
            "CA" or "CANADA" => "CA",
            _ => null
        };
    }

    // Formats a PayPal SDK error for a single log line. Prefers the typed PayPal Error — which carries the
    // debug_id correlation id — and falls back to the raw response body/status. The typed accessor is read in
    // the concrete catch and passed in, because TryGetError lives on the per-operation error type, not ApiError.
    private static string DescribeError(bool gotTyped, Error? typed, ApiError error)
    {
        if (gotTyped && typed is not null)
        {
            return $"{typed.Name}: {typed.Message} (debug_id={typed.DebugId})";
        }

        if (error.TryGetRawError(out var raw))
        {
            return $"HTTP {(int)raw.StatusCode}: {raw.ReadAsString()}";
        }

        return error.ToString() ?? "unknown PayPal error";
    }
}
