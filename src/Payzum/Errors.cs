using System;

namespace Payzum;

/// <summary>
/// Base class for everything this SDK throws.
/// </summary>
public class PayzumException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Human-readable description.</param>
    public PayzumException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with an inner cause.</summary>
    /// <param name="message">Human-readable description.</param>
    /// <param name="innerException">The underlying failure.</param>
    public PayzumException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised locally, before any network call, when the caller's input cannot work.
/// </summary>
public sealed class PayzumValidationException : PayzumException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="field">The offending argument.</param>
    /// <param name="message">What is wrong with it.</param>
    public PayzumValidationException(string field, string message)
        : base($"{field}: {message}")
    {
        Field = field;
    }

    /// <summary>The offending argument, when there is one.</summary>
    public string Field { get; }
}

/// <summary>
/// No HTTP response came back at all: DNS, TLS, timeout or reset.
/// </summary>
/// <remarks>
/// The server's state is unknown, which is why a create is not retried after one
/// unless it carried an idempotency key.
/// </remarks>
public sealed class PayzumTransportException : PayzumException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Human-readable description.</param>
    /// <param name="innerException">The underlying network failure.</param>
    public PayzumTransportException(string message, Exception? innerException = null)
        : base(message, innerException ?? new InvalidOperationException(message))
    {
    }
}

/// <summary>
/// A structured error returned by the API.
/// </summary>
public sealed class PayzumApiException : PayzumException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="statusCode">The HTTP status.</param>
    /// <param name="code">The raw wire code, always present.</param>
    /// <param name="message">The server message.</param>
    /// <param name="legacySlug">The buyer surface's legacy <c>error</c> field, when present.</param>
    /// <param name="retryAfterSeconds">What the server asked us to wait, when it said so.</param>
    public PayzumApiException(int statusCode, string code, string message,
        string? legacySlug = null, int? retryAfterSeconds = null)
        : base($"payzum: {statusCode} {code}: {message}")
    {
        StatusCode = statusCode;
        Code = code;
        ServerMessage = message;
        LegacySlug = legacySlug;
        RetryAfterSeconds = retryAfterSeconds;
    }

    /// <summary>The HTTP status.</summary>
    public int StatusCode { get; }

    /// <summary>The raw code, even when the API adds one this SDK does not know.</summary>
    public string Code { get; }

    /// <summary>The message the server sent. Diagnostic only.</summary>
    public string ServerMessage { get; }

    /// <summary>The buyer surface's legacy slug, when the API sent one.</summary>
    public string? LegacySlug { get; }

    /// <summary>Seconds the server asked us to wait, when it said so.</summary>
    public int? RetryAfterSeconds { get; }

    /// <summary>Whether this code is one of the sixteen documented values.</summary>
    public bool IsKnownCode => ErrorCodes.IsKnown(Code);

    /// <summary>Whether the client may retry this error.</summary>
    public bool IsRetryable => ErrorCodes.IsRetryable(Code);
}

/// <summary>
/// The API sent a status this SDK version does not know.
/// </summary>
/// <remarks>
/// Deliberately not a validation error: the caller's input is fine, the server's
/// vocabulary changed, and guessing would be worse than failing.
/// </remarks>
public sealed class PayzumUnknownStatusException : PayzumException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="surface">"merchant" or "buyer".</param>
    /// <param name="value">The value the API sent.</param>
    public PayzumUnknownStatusException(string surface, string value)
        : base($"payzum: unknown {surface} status \"{value}\"")
    {
        Surface = surface;
        Value = value;
    }

    /// <summary>Which surface the value came from.</summary>
    public string Surface { get; }

    /// <summary>The value the API sent.</summary>
    public string Value { get; }
}

/// <summary>
/// A webhook signature did not verify.
/// </summary>
/// <remarks>
/// An exception and never a boolean: a boolean can be ignored by accident, which
/// is exactly how an unsigned callback ends up fulfilling an order.
/// </remarks>
public sealed class PayzumSignatureException : PayzumException
{
    /// <summary>No signature header was present.</summary>
    public const string MissingHeader = "missing_header";

    /// <summary>The signature did not match.</summary>
    public const string BadSignature = "bad_signature";

    /// <summary>The signature was valid but the event is outside the replay window.</summary>
    public const string StaleEvent = "stale_event";

    /// <summary>The body carried no usable timestamp or could not be parsed.</summary>
    public const string MalformedPayload = "malformed_payload";

    /// <summary>Creates the exception.</summary>
    /// <param name="reason">One of the four documented reasons.</param>
    /// <param name="message">Explain what to check.</param>
    public PayzumSignatureException(string reason, string message)
        : base($"payzum webhook signature: {reason}: {message}")
    {
        Reason = reason;
    }

    /// <summary>
    /// One of <see cref="MissingHeader"/>, <see cref="BadSignature"/>,
    /// <see cref="StaleEvent"/> or <see cref="MalformedPayload"/>.
    /// </summary>
    public string Reason { get; }
}
