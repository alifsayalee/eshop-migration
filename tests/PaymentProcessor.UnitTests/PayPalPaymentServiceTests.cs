#nullable enable
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace eShop.PaymentProcessor.UnitTests;

/// <summary>
/// Unit tests for <see cref="PayPalPaymentService"/> after its migration to the PayPal Server SDK.
/// The SDK's <see cref="HttpClient"/> constructor argument is the test seam: a stub
/// <see cref="HttpMessageHandler"/> impersonates PayPal's OAuth token, authorization, capture, reauthorize
/// and void endpoints, so the service's UC2/UC3/UC4/UC5 orchestration is exercised with no real network.
/// </summary>
[TestClass]
public sealed class PayPalPaymentServiceTests
{
    private const int OrderId = 42;
    private const string AuthorizationId = "AUTH-ORIGINAL-123";

    public TestContext TestContext { get; set; } = null!;

    // ---- UC2: capture at the payment moment ----

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenCaptureCompleted_ReturnsTrueAndRecordsCaptureId()
    {
        // Authorization is fresh (within the 3-day honor window) and capture returns COMPLETED.
        var handler = new PayPalStubHandler
        {
            AuthorizationStatus = "CREATED",
            AuthorizationCreateTime = Iso(DateTimeOffset.UtcNow),
            CaptureStatus = "COMPLETED",
            CaptureId = "CAPTURE-999",
        };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsTrue(result);
        // §5: the capture id must be recorded back on the order as the settlement reference.
        await deps.Ordering.Received(1).UpdatePayPalReferencesAsync(OrderId, null, "CAPTURE-999", Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenCaptureStatusNotCompleted_ReturnsFalse()
    {
        var handler = new PayPalStubHandler
        {
            AuthorizationStatus = "CREATED",
            AuthorizationCreateTime = Iso(DateTimeOffset.UtcNow),
            CaptureStatus = "DECLINED",
        };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsFalse(result);
    }

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenCaptureReturnsErrorStatusCode_ReturnsFalse()
    {
        var handler = new PayPalStubHandler
        {
            AuthorizationStatus = "CREATED",
            AuthorizationCreateTime = Iso(DateTimeOffset.UtcNow),
            CaptureHttpStatus = HttpStatusCode.NotFound,
        };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsFalse(result);
    }

    // ---- UC3: re-authorization within the capture window ----

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenAuthorizationPastHonorWindow_ReauthorizesThenCaptures()
    {
        // Authorization aged past the 3-day honor window but still within validity → re-authorize, then capture.
        var handler = new PayPalStubHandler
        {
            AuthorizationStatus = "CREATED",
            AuthorizationCreateTime = Iso(DateTimeOffset.UtcNow.AddDays(-5)),
            ReauthorizedAuthorizationId = "AUTH-FRESH-456",
            CaptureStatus = "COMPLETED",
            CaptureId = "CAPTURE-1000",
        };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsTrue(result);
        Assert.IsTrue(handler.ReauthorizeCalled, "Expected the service to re-authorize past the honor window.");
        // UC3/§5: the refreshed authorization id must be persisted so a later void releases the live hold.
        await deps.Ordering.Received(1).UpdatePayPalReferencesAsync(OrderId, "AUTH-FRESH-456", null, Arg.Any<CancellationToken>());
        // The capture must target the fresh authorization id.
        Assert.IsTrue(handler.CapturedAuthorizationId is not null && handler.CapturedAuthorizationId.Contains("AUTH-FRESH-456"));
    }

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenReauthorizationFails_ReturnsFalse()
    {
        var handler = new PayPalStubHandler
        {
            AuthorizationStatus = "CREATED",
            AuthorizationCreateTime = Iso(DateTimeOffset.UtcNow.AddDays(-5)),
            ReauthorizeHttpStatus = HttpStatusCode.UnprocessableEntity,
        };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsFalse(result);
    }

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenAuthorizationExpiredBeyondValidity_ReturnsFalseWithoutCapture()
    {
        var handler = new PayPalStubHandler
        {
            AuthorizationStatus = "CREATED",
            AuthorizationCreateTime = Iso(DateTimeOffset.UtcNow.AddDays(-30)),
        };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsFalse(result);
        Assert.IsFalse(handler.ReauthorizeCalled);
        Assert.IsFalse(handler.CaptureCalled);
    }

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenAuthorizationAlreadyVoided_ReturnsFalse()
    {
        var handler = new PayPalStubHandler
        {
            AuthorizationStatus = "VOIDED",
            AuthorizationCreateTime = Iso(DateTimeOffset.UtcNow),
        };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsFalse(result);
        Assert.IsFalse(handler.CaptureCalled);
    }

    // ---- Fallback / configuration behavior ----

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenOrderHasNoAuthorizationId_FallsBackToPaymentSucceededFlag()
    {
        var handler = new PayPalStubHandler();
        var deps = BuildDependencies(handler, withAuthorizationId: false, paymentSucceeded: true);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        // With no authorization to capture, the service defers to the configured PaymentSucceeded flag.
        Assert.IsTrue(result);
        Assert.IsFalse(handler.CaptureCalled);
    }

    [TestMethod]
    public async Task ProcessPaymentAsync_WhenPayPalDisabled_FallsBackToPaymentSucceededFlag()
    {
        var handler = new PayPalStubHandler();
        var deps = BuildDependencies(handler, withAuthorizationId: true, usePayPal: false, paymentSucceeded: false);

        var result = await NewService(handler, deps).ProcessPaymentAsync(OrderId, TestContext.CancellationToken);

        Assert.IsFalse(result);
        Assert.IsFalse(handler.GetAuthorizationCalled);
    }

    // ---- UC4/UC5: void on cancellation before capture ----

    [TestMethod]
    public async Task VoidAuthorizationAsync_WhenVoidReturnsEmpty204_LogsSuccessNotError()
    {
        // Regression: PayPal returns 204 No Content (empty body) on a successful void; the SDK throws while
        // deserializing the empty body. The service must treat this as success, not log it as an error.
        var handler = new PayPalStubHandler { VoidHttpStatus = HttpStatusCode.NoContent };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        await NewService(handler, deps).VoidAuthorizationAsync(OrderId, TestContext.CancellationToken);

        Assert.IsTrue(handler.VoidCalled);
        Assert.IsFalse(deps.Logger.HasErrors, "A successful 204 void must not be logged as an error.");
        Assert.IsTrue(deps.Logger.Contains(LogLevel.Information, "Voided PayPal authorization"),
            "Expected an information log confirming the void succeeded.");
    }

    [TestMethod]
    public async Task VoidAuthorizationAsync_WhenAlreadyVoidedOrCaptured_DoesNotThrow()
    {
        // 422 means the authorization can no longer be voided — the service must swallow it (UC4/UC5 isolation).
        var handler = new PayPalStubHandler { VoidHttpStatus = HttpStatusCode.UnprocessableEntity };
        var deps = BuildDependencies(handler, withAuthorizationId: true);

        await NewService(handler, deps).VoidAuthorizationAsync(OrderId, TestContext.CancellationToken);

        Assert.IsTrue(handler.VoidCalled);
    }

    [TestMethod]
    public async Task VoidAuthorizationAsync_WhenOrderHasNoAuthorizationId_DoesNothing()
    {
        var handler = new PayPalStubHandler();
        var deps = BuildDependencies(handler, withAuthorizationId: false);

        await NewService(handler, deps).VoidAuthorizationAsync(OrderId, TestContext.CancellationToken);

        Assert.IsFalse(handler.VoidCalled);
    }

    // ---- test infrastructure ----

    private static string Iso(DateTimeOffset value) => value.ToString("o", CultureInfo.InvariantCulture);

    private sealed record Dependencies(
        IOrderingApiClient Ordering,
        IOptionsMonitor<PaymentOptions> Options,
        RecordingLogger<PayPalPaymentService> Logger);

    private static Dependencies BuildDependencies(
        PayPalStubHandler handler,
        bool withAuthorizationId,
        bool usePayPal = true,
        bool paymentSucceeded = true)
    {
        var orderDto = new OrderDto
        {
            OrderNumber = OrderId,
            Total = 99.99m,
            PayPalOrderId = "PPORDER-123",
            PayPalAuthorizationId = withAuthorizationId ? AuthorizationId : null,
        };

        var ordering = Substitute.For<IOrderingApiClient>();
        ordering.GetOrderAsync(OrderId, Arg.Any<CancellationToken>()).Returns(orderDto);

        var paymentOptions = new PaymentOptions
        {
            UsePayPal = usePayPal,
            PaymentSucceeded = paymentSucceeded,
            PayPalClientId = "test-client-id",
            PayPalClientSecret = "test-secret",
            PayPalEnvironment = "Sandbox",
            CurrencyCode = "USD",
        };
        var options = Substitute.For<IOptionsMonitor<PaymentOptions>>();
        options.CurrentValue.Returns(paymentOptions);

        var logger = new RecordingLogger<PayPalPaymentService>();
        return new Dependencies(ordering, options, logger);
    }

    private static PayPalPaymentService NewService(PayPalStubHandler handler, Dependencies deps)
    {
        var sdkClient = new PayPalServerSdkClient(
            new HttpClient(handler),
            new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = "test-client-id", ClientSecret = "test-secret" },
            });

        return new PayPalPaymentService(deps.Ordering, sdkClient, deps.Options, deps.Logger);
    }

    /// <summary>
    /// Minimal <see cref="ILogger{T}"/> that records the level and rendered message of each log entry, so tests
    /// can assert that (for example) a successful void is logged at Information and never at Error.
    /// </summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public bool HasErrors => Entries.Any(e => e.Level >= LogLevel.Error);

        public bool Contains(LogLevel level, string fragment) =>
            Entries.Any(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>
    /// Impersonates the PayPal REST endpoints the SDK calls: OAuth token, GET authorization, capture,
    /// reauthorize and void. Each test configures only the responses it cares about; the handler records
    /// which endpoints were hit so behavior (capture skipped, reauthorize fired, etc.) can be asserted.
    /// </summary>
    private sealed class PayPalStubHandler : HttpMessageHandler
    {
        public string AuthorizationStatus { get; init; } = "CREATED";
        public string? AuthorizationCreateTime { get; init; }
        public HttpStatusCode GetAuthorizationHttpStatus { get; init; } = HttpStatusCode.OK;

        public string? ReauthorizedAuthorizationId { get; init; }
        public HttpStatusCode ReauthorizeHttpStatus { get; init; } = HttpStatusCode.Created;

        public string? CaptureStatus { get; init; }
        public string CaptureId { get; init; } = "CAPTURE-DEFAULT";
        public HttpStatusCode CaptureHttpStatus { get; init; } = HttpStatusCode.Created;

        public HttpStatusCode VoidHttpStatus { get; init; } = HttpStatusCode.NoContent;

        public bool GetAuthorizationCalled { get; private set; }
        public bool ReauthorizeCalled { get; private set; }
        public bool CaptureCalled { get; private set; }
        public bool VoidCalled { get; private set; }
        public string? CapturedAuthorizationId { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (path.Contains("oauth2/token", StringComparison.OrdinalIgnoreCase))
            {
                return Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer","expires_in":32400}""");
            }

            if (path.EndsWith("/capture", StringComparison.OrdinalIgnoreCase))
            {
                CaptureCalled = true;
                CapturedAuthorizationId = path;
                if (CaptureHttpStatus != HttpStatusCode.OK && CaptureHttpStatus != HttpStatusCode.Created)
                {
                    return Json(CaptureHttpStatus, """{"name":"UNPROCESSABLE_ENTITY","message":"capture failed"}""");
                }

                var body = CaptureStatus is null
                    ? $$"""{"id":"{{CaptureId}}"}"""
                    : $$"""{"id":"{{CaptureId}}","status":"{{CaptureStatus}}"}""";
                return Json(CaptureHttpStatus, body);
            }

            if (path.EndsWith("/reauthorize", StringComparison.OrdinalIgnoreCase))
            {
                ReauthorizeCalled = true;
                if (ReauthorizeHttpStatus != HttpStatusCode.OK && ReauthorizeHttpStatus != HttpStatusCode.Created)
                {
                    return Json(ReauthorizeHttpStatus, """{"name":"UNPROCESSABLE_ENTITY","message":"reauth failed"}""");
                }

                return Json(ReauthorizeHttpStatus, $$"""{"id":"{{ReauthorizedAuthorizationId}}","status":"CREATED"}""");
            }

            if (path.EndsWith("/void", StringComparison.OrdinalIgnoreCase))
            {
                VoidCalled = true;
                if (VoidHttpStatus is HttpStatusCode.OK or HttpStatusCode.NoContent)
                {
                    // Real PayPal returns 204 No Content with an EMPTY body on a successful void; the SDK still
                    // tries to deserialize it into PaymentAuthorization. The service must treat this as success.
                    return Task.FromResult(new HttpResponseMessage(VoidHttpStatus));
                }

                return Json(VoidHttpStatus, """{"name":"UNPROCESSABLE_ENTITY","message":"cannot void"}""");
            }

            if (path.Contains("/payments/authorizations/", StringComparison.OrdinalIgnoreCase) && request.Method == HttpMethod.Get)
            {
                GetAuthorizationCalled = true;
                if (GetAuthorizationHttpStatus != HttpStatusCode.OK)
                {
                    return Json(GetAuthorizationHttpStatus, """{"name":"RESOURCE_NOT_FOUND","message":"not found"}""");
                }

                var createTime = AuthorizationCreateTime is null ? string.Empty : $$""","create_time":"{{AuthorizationCreateTime}}" """;
                return Json(HttpStatusCode.OK, $$"""{"id":"{{AuthorizationId}}","status":"{{AuthorizationStatus}}"{{createTime}}}""");
            }

            return Json(HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND","message":"unexpected path"}""");
        }

        private static Task<HttpResponseMessage> Json(HttpStatusCode status, string body) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
    }
}
