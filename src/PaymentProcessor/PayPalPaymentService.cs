#nullable enable
using System.Globalization;
using System.Text.Json;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;

namespace eShop.PaymentProcessor;

/// <summary>
/// Settlement-side PayPal integration, implemented against the PayPal Server SDK
/// (<see cref="PayPalServerSdkClient"/>). Covers the payment moment (UC2 capture, UC3 re-authorize) and
/// the release of held funds when an order is cancelled before capture (UC4/UC5 void).
/// The SDK owns OAuth token acquisition/refresh, retries, and typed (de)serialization; this class owns
/// the business orchestration and the rule that PayPal failures never roll back eShop's order lifecycle.
/// </summary>
public sealed class PayPalPaymentService(
    IOrderingApiClient orderingApiClient,
    PayPalServerSdkClient payPalClient,
    IOptionsMonitor<PaymentOptions> options,
    ILogger<PayPalPaymentService> logger) : IPaymentService
{
    // PayPal honors an authorization for 3 days; it remains valid (re-authorizable) for up to 29 days.
    private const double HonorWindowDays = 3;
    private const double ValidityWindowDays = 29;

    // UC2 + UC3: Capture the held authorization when stock is confirmed.
    public async Task<bool> ProcessPaymentAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue;

        if (!IsPayPalConfigured(settings))
        {
            logger.LogInformation("PayPal not configured; falling back to PaymentSucceeded flag for order {OrderId}", orderId);
            return settings.PaymentSucceeded;
        }

        var order = await orderingApiClient.GetOrderAsync(orderId, cancellationToken);
        if (order is null)
        {
            logger.LogWarning("Unable to load order {OrderId} from Ordering.API", orderId);
            return false;
        }

        if (string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            logger.LogWarning("Order {OrderId} has no PayPalAuthorizationId; falling back to PaymentSucceeded flag", orderId);
            return settings.PaymentSucceeded;
        }

        var authorizationId = order.PayPalAuthorizationId;

        // UC3: inspect the held authorization and re-authorize if it has aged past the 3-day honor window.
        var authorization = await GetAuthorizationAsync(authorizationId, orderId, cancellationToken);
        if (authorization is null)
        {
            logger.LogWarning("Could not retrieve PayPal authorization {AuthId} for order {OrderId}", authorizationId, orderId);
            return false;
        }

        if (authorization.Status == AuthorizationStatus.Voided ||
            authorization.Status == AuthorizationStatus.Captured)
        {
            logger.LogWarning("Authorization {AuthId} for order {OrderId} is already {Status}", authorizationId, orderId, authorization.Status?.Value);
            return false;
        }

        if (TryGetAuthorizationAgeDays(authorization.CreateTime, out var ageDays))
        {
            if (ageDays >= ValidityWindowDays)
            {
                // Authorization expired — funds can no longer be secured. Treat as capture failure (UC3 → cancel path).
                logger.LogWarning("Authorization {AuthId} for order {OrderId} has expired ({AgeDays:F1} days old)", authorizationId, orderId, ageDays);
                return false;
            }

            if (ageDays >= HonorWindowDays)
            {
                // UC3: Past the 3-day honor window — re-authorize to obtain a fresh hold before capturing.
                logger.LogInformation("Authorization {AuthId} is {AgeDays:F1} days old; re-authorizing for order {OrderId}", authorizationId, ageDays, orderId);
                var reauthKey = $"reauth-{orderId}-{authorizationId}";
                var newAuthId = await ReauthorizeAsync(authorizationId, order.Total, settings.CurrencyCode, reauthKey, orderId, cancellationToken);
                if (string.IsNullOrEmpty(newAuthId))
                {
                    logger.LogWarning("Re-authorization failed for order {OrderId}", orderId);
                    return false;
                }

                authorizationId = newAuthId;
                logger.LogInformation("Re-authorization succeeded. New authorization {AuthId} for order {OrderId}", authorizationId, orderId);

                // UC3/§5: the refreshed authorization id must travel with the order so a later void
                // (UC4/UC5) releases the live hold rather than the stale one.
                await orderingApiClient.UpdatePayPalReferencesAsync(orderId, authorizationId, null, cancellationToken);
            }
        }

        // UC2: Capture the (possibly re-authorized) hold.
        var captureKey = $"capture-{orderId}-{authorizationId}";
        var captureId = await CaptureAsync(authorizationId, captureKey, orderId, cancellationToken);
        if (string.IsNullOrEmpty(captureId))
        {
            logger.LogWarning("PayPal capture for order {OrderId} did not complete", orderId);
            return false;
        }

        logger.LogInformation("PayPal capture for order {OrderId} succeeded. CaptureId={CaptureId}", orderId, captureId);

        // §5: record the capture id as the settlement reference on the order.
        await orderingApiClient.UpdatePayPalReferencesAsync(orderId, null, captureId, cancellationToken);

        return true;
    }

    // UC4 + UC5: Void the authorization when the order is cancelled before capture.
    public async Task VoidAuthorizationAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var settings = options.CurrentValue;

        if (!IsPayPalConfigured(settings))
        {
            return;
        }

        var order = await orderingApiClient.GetOrderAsync(orderId, cancellationToken);
        if (order is null || string.IsNullOrWhiteSpace(order.PayPalAuthorizationId))
        {
            logger.LogInformation("Order {OrderId} has no PayPalAuthorizationId; nothing to void", orderId);
            return;
        }

        var voidKey = $"void-{orderId}-{order.PayPalAuthorizationId}";
        await VoidAsync(order.PayPalAuthorizationId, voidKey, orderId, cancellationToken);
    }

    // ---- SDK call wrappers ----
    // Each wrapper isolates a single PayPal operation so that a PayPal/network failure is logged with the
    // PayPal-side detail and converted into a benign result (null / no-op) — it never propagates out to
    // roll back or block eShop's order lifecycle.

    // GET /v2/payments/authorizations/{id} — read status + age for UC3. (Safe GET: no idempotency key.)
    private async Task<PaymentAuthorization?> GetAuthorizationAsync(string authorizationId, int orderId, CancellationToken ct)
    {
        try
        {
            return await payPalClient.Payments.GetAuthorizedPayment(authorizationId, null, null, ct);
        }
        catch (SdkException<GetAuthorizedPaymentError> ex)
        {
            logger.LogWarning("PayPal get-authorization failed for order {OrderId} (authorization {AuthId}): {Detail}",
                orderId, authorizationId, DescribeError(ex.Error.TryGetError(out var e), e, ex.Error));
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error retrieving PayPal authorization {AuthId} for order {OrderId}", authorizationId, orderId);
            return null;
        }
    }

    // POST /v2/payments/authorizations/{id}/reauthorize — UC3. Returns the new authorization id, or null.
    private async Task<string?> ReauthorizeAsync(
        string authorizationId, decimal amount, string currencyCode, string requestId, int orderId, CancellationToken ct)
    {
        try
        {
            // Reauthorize for the order's full amount in the configured currency.
            var body = new ReauthorizeRequest
            {
                Amount = new Money
                {
                    CurrencyCode = currencyCode,
                    Value = amount.ToString("F2", CultureInfo.InvariantCulture),
                },
            };

            // §3.2 idempotency: the stable requestId ensures a retry never places a second hold.
            var result = await payPalClient.Payments.ReauthorizePayment(authorizationId, requestId, null, body, ct: ct);
            return result.Id;
        }
        catch (SdkException<ReauthorizePaymentError> ex)
        {
            logger.LogWarning("PayPal reauthorize failed for order {OrderId} (authorization {AuthId}): {Detail}",
                orderId, authorizationId, DescribeError(ex.Error.TryGetError(out var e), e, ex.Error));
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error re-authorizing PayPal authorization {AuthId} for order {OrderId}", authorizationId, orderId);
            return null;
        }
    }

    // POST /v2/payments/authorizations/{id}/capture — UC2. Returns the capture id only when COMPLETED.
    private async Task<string?> CaptureAsync(string authorizationId, string requestId, int orderId, CancellationToken ct)
    {
        try
        {
            // §3.2 idempotency: the stable requestId ensures a retry never captures twice.
            // Full capture for the authorized amount → null body (eShop has no partial-capture notion).
            var capture = await payPalClient.Payments.CaptureAuthorizedPayment(authorizationId, null, requestId, null, null, ct: ct);
            return capture.Status == CaptureStatus.Completed ? capture.Id : null;
        }
        catch (SdkException<CaptureAuthorizedPaymentError> ex)
        {
            logger.LogWarning("PayPal capture failed for order {OrderId} (authorization {AuthId}): {Detail}",
                orderId, authorizationId, DescribeError(ex.Error.TryGetError(out var e), e, ex.Error));
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error capturing PayPal authorization {AuthId} for order {OrderId}", authorizationId, orderId);
            return null;
        }
    }

    // POST /v2/payments/authorizations/{id}/void — UC4/UC5. Failures never block eShop's cancellation.
    private async Task VoidAsync(string authorizationId, string requestId, int orderId, CancellationToken ct)
    {
        try
        {
            // §3.2 idempotency: the stable requestId ensures a retry never voids twice.
            await payPalClient.Payments.VoidPayment(authorizationId, null, null, requestId, ct: ct);
            logger.LogInformation("Voided PayPal authorization {AuthId} for order {OrderId}", authorizationId, orderId);
        }
        catch (SdkException<VoidPaymentError> ex)
        {
            // PayPal returns 422 UNPROCESSABLE_ENTITY when the authorization can no longer be voided (already
            // voided or captured) — idempotent, nothing to do. Note 422 maps to the typed Error accessor, not
            // RawError, so it must be read via TryGetError rather than TryGetRawError.
            if (ex.Error.TryGetError(out var err))
            {
                if (string.Equals(err.Name, "UNPROCESSABLE_ENTITY", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogInformation("Authorization {AuthId} for order {OrderId} was already voided or captured", authorizationId, orderId);
                }
                else
                {
                    logger.LogWarning("PayPal void failed for order {OrderId} (authorization {AuthId}): {Detail}",
                        orderId, authorizationId, DescribeError(true, err, ex.Error));
                }

                return;
            }

            logger.LogWarning("PayPal void failed for order {OrderId} (authorization {AuthId}): {Detail}",
                orderId, authorizationId, DescribeError(false, null, ex.Error));
        }
        catch (JsonException)
        {
            // A successful void returns 204 No Content with an empty body, but the SDK models the response as
            // PaymentAuthorization JSON and throws while deserializing the empty body. This is only reachable on
            // a 2xx status (a non-2xx throws SdkException<VoidPaymentError> before the success body is read), so
            // for void it unambiguously means the hold was released — treat it as success.
            logger.LogInformation("Voided PayPal authorization {AuthId} for order {OrderId}", authorizationId, orderId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error voiding PayPal authorization {AuthId} for order {OrderId}", authorizationId, orderId);
        }
    }

    // ---- helpers ----

    private static bool IsPayPalConfigured(PaymentOptions settings) =>
        settings.UsePayPal &&
        !string.IsNullOrWhiteSpace(settings.PayPalClientId) &&
        !string.IsNullOrWhiteSpace(settings.PayPalClientSecret);

    // PayPal's create_time is an ISO-8601 string on the SDK model; parse it to compute the hold's age.
    private static bool TryGetAuthorizationAgeDays(string? createTime, out double ageDays)
    {
        ageDays = 0;
        if (string.IsNullOrWhiteSpace(createTime))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                createTime, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created))
        {
            return false;
        }

        ageDays = (DateTimeOffset.UtcNow - created).TotalDays;
        return true;
    }

    // Formats a PayPal SDK error for a single log line (Gate 4: correlation id on failure). Prefers the typed
    // PayPal Error — which carries the debug_id correlation id — and falls back to the raw response body/status.
    // The typed accessor is read in the concrete catch and passed in, because TryGetError lives on the
    // per-operation error type, not on the ApiError base.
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
