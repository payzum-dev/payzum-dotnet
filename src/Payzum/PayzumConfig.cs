using System;

namespace Payzum;

/// <summary>
/// Client configuration, validated once at construction.
/// </summary>
public sealed class PayzumConfig
{
    /// <summary>The production API host.</summary>
    /// <remarks><c>api.payzum.com</c> does NOT serve the API; this host does.</remarks>
    public const string ProductionBaseUrl = "https://merchant.payzum.com";

    /// <summary>Staging: isolated data and separate API keys.</summary>
    public const string SandboxBaseUrl = "https://staging.payzum.com";

    /// <summary>Creates a production configuration.</summary>
    /// <param name="apiKey">The merchant API key.</param>
    public PayzumConfig(string apiKey)
        : this(apiKey, ProductionBaseUrl, TimeSpan.FromSeconds(30), 3)
    {
    }

    /// <summary>Creates a configuration.</summary>
    /// <param name="apiKey">The merchant API key.</param>
    /// <param name="baseUrl">The API host. Must be https.</param>
    /// <param name="timeout">Per-request timeout. At least one second.</param>
    /// <param name="maxRetries">Attempts after the first, for retryable failures only.</param>
    /// <exception cref="PayzumValidationException">A value cannot work.</exception>
    public PayzumConfig(string apiKey, string baseUrl, TimeSpan timeout, int maxRetries)
    {
        // The server checks length >= 32 and nothing else — no hex, no fixed 64.
        // Being stricter here would reject keys the API accepts.
        if (string.IsNullOrEmpty(apiKey) || apiKey.Length < 32)
        {
            throw new PayzumValidationException(
                "apiKey",
                "must be at least 32 characters; keys come from Dashboard → Settings → API Keys");
        }

        if (baseUrl is null || !baseUrl.StartsWith("https://", StringComparison.Ordinal))
        {
            throw new PayzumValidationException("baseUrl", "must be https — the API key travels in a header");
        }

        if (timeout < TimeSpan.FromSeconds(1))
        {
            throw new PayzumValidationException("timeout", "must be at least 1 second");
        }

        if (maxRetries < 0)
        {
            throw new PayzumValidationException("maxRetries", "cannot be negative");
        }

        ApiKey = apiKey;
        BaseUrl = baseUrl;
        Timeout = timeout;
        MaxRetries = maxRetries;
    }

    /// <summary>The merchant API key.</summary>
    public string ApiKey { get; }

    /// <summary>The API host.</summary>
    public string BaseUrl { get; }

    /// <summary>Per-request timeout.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>Attempts after the first, for retryable failures only.</summary>
    public int MaxRetries { get; }
}
