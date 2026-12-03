using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Payzum;

/// <summary>
/// Verification for the three webhook families Payzum sends.
/// </summary>
/// <remarks>
/// <para>
/// They are NOT interchangeable, and confusing them is the most expensive
/// mistake you can make with this API — 20 of the 21 Payzum cart plugins read
/// <c>x-payzum-signature</c> (the mass-payout header) for a payment IPN. The
/// signature never verifies, deliveries 401, the gateway retries five times and
/// dead-letters, and the order is silently never fulfilled.
/// </para>
/// <list type="table">
///   <item><description>payment IPN — HMAC-SHA-512, <c>x-nowpayments-sig</c>, key-sorted JSON</description></item>
///   <item><description>CoinPayments IPN — HMAC-SHA-512, <c>HMAC</c>, form-urlencoded</description></item>
///   <item><description>mass payout — HMAC-SHA-256, <c>X-Payzum-Signature</c>, JSON as sent</description></item>
/// </list>
/// <para>
/// Header names are fixed and owned by this class. They are deliberately not
/// parameters: a setting is an invitation to fill it with the wrong value, which
/// is precisely how the plugins went wrong.
/// </para>
/// </remarks>
public sealed class WebhookVerifier
{
    private static readonly char[] FormPairSeparator = { '=' };

    private static readonly string[] EventIdKeys = { "event_id", "eventId", "ipn_id" };

    /// <summary>
    /// The five event types the payment IPN emits — five, not two.
    /// </summary>
    /// <remarks>
    /// An integration that handles only paid/expired silently discards the three
    /// others, including the two that matter for security. There is deliberately
    /// no <c>invoice.partial</c> and no cancellation event: the gateway sends no
    /// IPN for those.
    /// </remarks>
    public static readonly string[] IpnEventTypes =
    {
        "invoice.paid",
        "invoice.expired",
        "late_deposit_received",
        "wrong_token_received",
        "suspicious_token_received",
    };

    /// <summary>The payment IPN signature header. Fixed — see the class remarks.</summary>
    public const string PaymentIpnHeader = "x-nowpayments-sig";

    /// <summary>The mass-payout header. Note this is NOT the payment IPN header.</summary>
    public const string MassPayoutHeader = "x-payzum-signature";

    /// <summary>The CoinPayments-mode header.</summary>
    public const string CoinPaymentsHeader = "hmac";

    /// <summary>The deduplication header. Unsigned — see <see cref="EventIdFromPayload"/>.</summary>
    public const string EventIdHeader = "x-payzum-event-id";

    /// <summary>The default replay window: ten minutes, in both directions.</summary>
    public static readonly TimeSpan DefaultReplayWindow = TimeSpan.FromSeconds(600);

    private readonly string secret;
    private readonly TimeSpan replayWindow;

    /// <summary>Creates a verifier with the documented ten-minute window.</summary>
    /// <param name="secret">The webhook secret, shown once at merchant creation or rotation.</param>
    /// <exception cref="PayzumSignatureException">The secret is empty.</exception>
    public WebhookVerifier(string secret)
        : this(secret, DefaultReplayWindow)
    {
    }

    /// <summary>Creates a verifier with a custom replay window.</summary>
    /// <param name="secret">The webhook secret.</param>
    /// <param name="replayWindow">How far from now a signed timestamp may be. Must be positive.</param>
    /// <exception cref="PayzumSignatureException">The secret is empty or the window is not positive.</exception>
    public WebhookVerifier(string secret, TimeSpan replayWindow)
    {
        if (string.IsNullOrEmpty(secret))
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.MalformedPayload,
                "webhook secret is empty; it is shown once, at merchant creation or rotation");
        }

        if (replayWindow <= TimeSpan.Zero)
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.MalformedPayload,
                "replay window must be positive");
        }

        this.secret = secret;
        this.replayWindow = replayWindow;
    }

    /// <summary>Verify a payment IPN and return its decoded payload.</summary>
    /// <remarks>
    /// <paramref name="rawBody"/> must be the bytes exactly as received, before
    /// any deserialisation: re-serialising reorders keys and breaks the signature.
    /// </remarks>
    /// <param name="rawBody">The raw request body.</param>
    /// <param name="headers">Request headers; name lookup is case-insensitive.</param>
    /// <param name="now">Injected clock, so tests never depend on the wall clock.</param>
    /// <returns>The decoded payload, with numbers as exact strings.</returns>
    /// <exception cref="PayzumSignatureException">Verification failed.</exception>
    public System.Collections.Generic.Dictionary<string, object?> VerifyPaymentIpn(
        string rawBody,
        System.Collections.Generic.IReadOnlyDictionary<string, string> headers,
        DateTimeOffset? now = null)
    {
        AssertSignature(rawBody, headers, PaymentIpnHeader, useSha512: true);

        var payload = Json.Decode(rawBody);
        AssertFresh(payload.TryGetValue("event_at", out var eventAt) ? eventAt : null, now);

        // The event id is signed inside the body; the header is only an
        // optimisation. If they disagree, this is not the delivery that was
        // signed, and deduplicating on the header would let a captured body be
        // replayed with a fresh id inside the replay window.
        var headerId = EventId(headers);
        if (headerId is not null && headerId != EventIdFromPayload(payload))
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.BadSignature,
                "x-payzum-event-id does not match the signed event_id");
        }

        return payload;
    }

    /// <summary>Verify a mass-payout webhook and return its payload.</summary>
    /// <param name="rawBody">The raw request body.</param>
    /// <param name="headers">Request headers.</param>
    /// <param name="now">Injected clock.</param>
    /// <returns>The decoded payload.</returns>
    /// <exception cref="PayzumSignatureException">Verification failed.</exception>
    public System.Collections.Generic.Dictionary<string, object?> VerifyMassPayout(
        string rawBody,
        System.Collections.Generic.IReadOnlyDictionary<string, string> headers,
        DateTimeOffset? now = null)
    {
        AssertSignature(rawBody, headers, MassPayoutHeader, useSha512: false);

        var payload = Json.Decode(rawBody);
        AssertFresh(payload.TryGetValue("eventAt", out var eventAt) ? eventAt : null, now);

        var headerId = EventId(headers);
        if (headerId is not null && headerId != EventIdFromPayload(payload))
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.BadSignature,
                "x-payzum-event-id does not match the signed eventId");
        }

        return payload;
    }

    /// <summary>Verify a CoinPayments-shaped IPN and return its form fields.</summary>
    /// <remarks>
    /// There is no freshness check: the payload carries no timestamp, so a replay
    /// window is impossible. Deduplicating on <c>ipn_id</c> is the only defence
    /// available, and it is the caller's job.
    /// </remarks>
    /// <param name="rawBody">The raw form-urlencoded body.</param>
    /// <param name="headers">Request headers.</param>
    /// <returns>The form fields.</returns>
    /// <exception cref="PayzumSignatureException">Verification failed.</exception>
    public System.Collections.Generic.Dictionary<string, string> VerifyCoinPaymentsIpn(
        string rawBody,
        System.Collections.Generic.IReadOnlyDictionary<string, string> headers)
    {
        AssertSignature(rawBody, headers, CoinPaymentsHeader, useSha512: true);

        var fields = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var pair in rawBody.Split('&'))
        {
            if (pair.Length == 0)
            {
                continue;
            }

            var parts = pair.Split(FormPairSeparator, 2);
            var key = WebUtility.UrlDecode(parts[0].Replace("+", " ")) ?? string.Empty;
            var value = parts.Length > 1
                ? WebUtility.UrlDecode(parts[1].Replace("+", " ")) ?? string.Empty
                : string.Empty;
            fields[key] = value;
        }

        return fields;
    }

    /// <summary>The deduplication id from the header.</summary>
    /// <remarks>
    /// The header is NOT covered by the signature, so prefer
    /// <see cref="EventIdFromPayload"/>, which reads the signed value.
    /// </remarks>
    /// <param name="headers">Request headers.</param>
    /// <returns>The header value, or null.</returns>
    public static string? EventId(System.Collections.Generic.IReadOnlyDictionary<string, string> headers) =>
        HeaderValue(headers, EventIdHeader);

    /// <summary>The deduplication id carried INSIDE the signed body.</summary>
    /// <remarks>
    /// The payment IPN signs <c>event_id</c>, a mass payout signs <c>eventId</c>
    /// and a CoinPayments IPN signs <c>ipn_id</c>. Retries reuse the value, so a
    /// second delivery with the same id must be a no-op — and because it is
    /// inside the signed body, an attacker cannot forge a new one from a captured
    /// delivery.
    /// </remarks>
    /// <param name="payload">A verified payload.</param>
    /// <returns>The signed id, or null.</returns>
    public static string? EventIdFromPayload(System.Collections.Generic.IReadOnlyDictionary<string, object?> payload)
    {
        foreach (var key in EventIdKeys)
        {
            if (payload.TryGetValue(key, out var value) && value is string text && text.Length > 0)
            {
                return text;
            }
        }

        return null;
    }

    /// <summary>Whether the event is one of the five documented types.</summary>
    /// <param name="eventType">The event name.</param>
    /// <returns><see langword="true"/> for a documented type.</returns>
    public static bool IsIpnEventType(string? eventType) =>
        eventType is not null && Array.IndexOf(IpnEventTypes, eventType) >= 0;

    private void AssertSignature(
        string rawBody,
        System.Collections.Generic.IReadOnlyDictionary<string, string> headers,
        string headerName,
        bool useSha512)
    {
        var provided = HeaderValue(headers, headerName);

        if (provided is null || provided.Length == 0)
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.MissingHeader,
                $"missing \"{headerName}\" header. If you are seeing \"x-payzum-signature\" instead, " +
                "that is the mass-payout header and this is a different webhook family.");
        }

        var body = Encoding.UTF8.GetBytes(rawBody);
        var key = Encoding.UTF8.GetBytes(secret);

        using HMAC hmac = useSha512 ? new HMACSHA512(key) : new HMACSHA256(key);
        var expected = hmac.ComputeHash(body);

        var given = provided!.Trim().ToLowerInvariant();

        // Hex is case-insensitive. Check the decoded length before comparing, so a
        // truncated signature cannot reach the fixed-time comparison at all.
        if (given.Length != expected.Length * 2)
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.BadSignature,
                "webhook signature has the wrong length");
        }

        var decoded = new byte[expected.Length];
        for (var index = 0; index < expected.Length; index++)
        {
            var high = HexValue(given[index * 2]);
            var low = HexValue(given[(index * 2) + 1]);

            if (high < 0 || low < 0)
            {
                throw new PayzumSignatureException(
                    PayzumSignatureException.BadSignature,
                    "webhook signature is not hexadecimal");
            }

            decoded[index] = (byte)((high << 4) | low);
        }

        if (!FixedTimeEquals(expected, decoded))
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.BadSignature,
                "signature does not match. Verify against the RAW request bytes before parsing the JSON — " +
                "re-serialising reorders keys and breaks it.");
        }
    }

    /// <summary>
    /// Compare two buffers without an early exit.
    /// </summary>
    /// <remarks>
    /// Hand-rolled because <c>CryptographicOperations.FixedTimeEquals</c> does not
    /// exist on netstandard2.0. The lengths are equal by construction here, so the
    /// loop runs a constant number of times for the inputs it is given.
    /// </remarks>
    private static bool FixedTimeEquals(byte[] left, byte[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        var difference = 0;
        for (var index = 0; index < left.Length; index++)
        {
            difference |= left[index] ^ right[index];
        }

        return difference == 0;
    }

    private static int HexValue(char character) => character switch
    {
        >= '0' and <= '9' => character - '0',
        >= 'a' and <= 'f' => character - 'a' + 10,
        >= 'A' and <= 'F' => character - 'A' + 10,
        _ => -1,
    };

    private void AssertFresh(object? rawTimestamp, DateTimeOffset? now)
    {
        if (rawTimestamp is not string text || text.Length == 0)
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.MalformedPayload,
                "signed payload carries no usable timestamp, so replay cannot be ruled out");
        }

        if (!long.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds < 0)
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.MalformedPayload,
                "event timestamp is not a unix second");
        }

        var current = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();

        // Guard both directions: a far-future timestamp is clock skew or a forged
        // replay, and neither should be accepted. Compared in seconds so an
        // arbitrary int64 cannot overflow a TimeSpan and pass as fresh.
        var window = (long)replayWindow.TotalSeconds;
        if (Math.Abs(current - seconds) > window)
        {
            throw new PayzumSignatureException(
                PayzumSignatureException.StaleEvent,
                $"event timestamp {seconds} is outside the {window}s window around {current}. " +
                "The signature is valid — this is a replay guard.");
        }
    }

    /// <summary>
    /// Case-insensitive header lookup, including the CGI form.
    /// </summary>
    /// <remarks>
    /// Frameworks normalise header casing differently — ASP.NET Core preserves it,
    /// some reverse proxies lower-case it — and matching case-sensitively would
    /// work in development and fail in production.
    /// </remarks>
    private static string? HeaderValue(
        System.Collections.Generic.IReadOnlyDictionary<string, string> headers,
        string name)
    {
        if (headers.TryGetValue(name, out var direct))
        {
            return direct;
        }

        var want = name.ToLowerInvariant().Replace('_', '-');

        foreach (var pair in headers)
        {
            var normalised = pair.Key.ToLowerInvariant().Replace('_', '-');
            if (normalised == want || normalised == "http-" + want)
            {
                return pair.Value;
            }
        }

        return null;
    }
}
