using System;
using System.Collections.Generic;

namespace Payzum;

/// <summary>
/// The sixteen error codes the API emits.
/// </summary>
/// <remarks>
/// Branch on the code, never on the message: message text changes between
/// releases.
/// </remarks>
public static class ErrorCodes
{
    /// <summary>The API key is missing from the request.</summary>
    public const string ApiKeyMissing = "API_KEY_MISSING";

    /// <summary>The API key is not in a shape the API accepts.</summary>
    public const string ApiKeyMalformed = "API_KEY_MALFORMED";

    /// <summary>The API key does not exist.</summary>
    public const string ApiKeyNotFound = "API_KEY_NOT_FOUND";

    /// <summary>The merchant account is suspended.</summary>
    public const string MerchantSuspended = "MERCHANT_SUSPENDED";

    /// <summary>Too many requests in the window. Retryable.</summary>
    public const string RateLimitExceeded = "RATE_LIMIT_EXCEEDED";

    /// <summary>The request itself is invalid.</summary>
    public const string InvalidRequest = "INVALID_REQUEST";

    /// <summary>The requested asset is not supported.</summary>
    public const string CurrencyNotSupported = "CURRENCY_NOT_SUPPORTED";

    /// <summary>The rate provider is down. Retryable.</summary>
    public const string RateProviderDown = "RATE_PROVIDER_DOWN";

    /// <summary>Too many open invoices. Arrives as a 429 and is deliberately NOT retryable.</summary>
    public const string QuotaExceeded = "QUOTA_EXCEEDED";

    /// <summary>No invoice matches the identifier.</summary>
    public const string PaymentNotFound = "PAYMENT_NOT_FOUND";

    /// <summary>The API failed. Retryable.</summary>
    public const string InternalError = "INTERNAL_ERROR";

    /// <summary>The amount is below the network minimum.</summary>
    public const string AmountBelowMinimum = "AMOUNT_BELOW_MINIMUM";

    /// <summary>No asset is eligible for this merchant.</summary>
    public const string NoEligibleCurrencies = "NO_ELIGIBLE_CURRENCIES";

    /// <summary>The requested range is too large.</summary>
    public const string RangeTooLarge = "RANGE_TOO_LARGE";

    /// <summary>Export history is unavailable.</summary>
    public const string ExportHistoryUnavailable = "EXPORT_HISTORY_UNAVAILABLE";

    /// <summary>The requested report does not exist.</summary>
    public const string ReportNotFound = "REPORT_NOT_FOUND";

    private static readonly HashSet<string> KnownCodes = new(StringComparer.Ordinal)
    {
        ApiKeyMissing, ApiKeyMalformed, ApiKeyNotFound, MerchantSuspended,
        RateLimitExceeded, InvalidRequest, CurrencyNotSupported, RateProviderDown,
        QuotaExceeded, PaymentNotFound, InternalError, AmountBelowMinimum,
        NoEligibleCurrencies, RangeTooLarge, ExportHistoryUnavailable, ReportNotFound,
    };

    private static readonly HashSet<string> RetryableCodes = new(StringComparer.Ordinal)
    {
        RateLimitExceeded, InternalError, RateProviderDown,
    };

    /// <summary>Every documented code.</summary>
    public static IReadOnlyCollection<string> All => KnownCodes;

    /// <summary>Whether the API emits this code at all.</summary>
    /// <param name="code">The raw code.</param>
    /// <returns><see langword="true"/> for one of the sixteen.</returns>
    public static bool IsKnown(string? code) => code is not null && KnownCodes.Contains(code);

    /// <summary>
    /// Whether retrying this code is sane.
    /// </summary>
    /// <remarks>
    /// Only three codes are retryable. <see cref="QuotaExceeded"/> is excluded
    /// even though it arrives as a 429: it means too many invoices are open at
    /// once, so retrying makes it worse.
    /// </remarks>
    /// <param name="code">The raw code.</param>
    /// <returns><see langword="true"/> for the three transient failures.</returns>
    public static bool IsRetryable(string? code) => code is not null && RetryableCodes.Contains(code);
}
