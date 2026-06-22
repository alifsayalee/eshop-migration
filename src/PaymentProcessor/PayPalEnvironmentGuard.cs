#nullable enable
namespace eShop.PaymentProcessor;

/// <summary>
/// Startup guard that fails fast if PayPal is configured for any environment other than Sandbox.
/// The PayPal Server SDK models only the Sandbox environment, and Sandbox is the mandated target for all
/// development and testing — so a misconfigured "Live"/"Production" value is rejected explicitly at startup
/// rather than being silently downgraded to Sandbox (Gate 2: test/prod environments cannot be confused).
/// </summary>
public static class PayPalEnvironmentGuard
{
    public const string Sandbox = "Sandbox";

    public static void EnsureSandbox(string? configuredEnvironment)
    {
        // Absent/blank means "use the default", which is Sandbox — allowed.
        if (string.IsNullOrWhiteSpace(configuredEnvironment))
        {
            return;
        }

        if (!string.Equals(configuredEnvironment.Trim(), Sandbox, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"PayPal environment '{configuredEnvironment}' is not supported. The PayPal Server SDK targets the " +
                $"Sandbox environment only; set the PayPal environment configuration to '{Sandbox}' (or leave it unset).");
        }
    }
}
