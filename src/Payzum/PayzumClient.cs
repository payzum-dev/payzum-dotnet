using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Payzum;

/// <summary>
/// HTTP client for the Payzum API: auth, retries, backoff, typed errors.
/// </summary>
/// <remarks>
/// <para>
/// Only three of the sixteen error codes are retryable. <c>QUOTA_EXCEEDED</c>
/// arrives as a 429 and is NOT one of them — it means too many invoices are open,
/// so retrying makes the situation worse. Treating every 429 as retryable is the
/// obvious mistake.
/// </para>
/// <para>
/// More importantly, an unsafe request is never retried automatically: invoice
/// creation accepts an <c>Idempotency-Key</c>, but the API documents that as
/// best-effort with roughly 60 seconds of eventual consistency, and it does not
/// enforce order_id uniqueness. A blind retry can create a second real invoice
/// and charge twice.
/// </para>
/// </remarks>
public sealed class PayzumClient
{
    /// <summary>Seconds to wait before the first safe retry of a create call.</summary>
    public const int ConsistencyWindowSeconds = 60;

    private const int MaxBackoffSeconds = 60;

    private static readonly string[] PriceAmountFields = { "price_amount" };

    private static readonly Random Jitter = new();

    private readonly PayzumConfig config;
    private readonly IPayzumTransport transport;
    private readonly Func<TimeSpan, CancellationToken, Task> sleeper;

    /// <summary>Creates a client for production.</summary>
    /// <param name="apiKey">The merchant API key.</param>
    public PayzumClient(string apiKey)
        : this(new PayzumConfig(apiKey))
    {
    }

    /// <summary>Creates a client.</summary>
    /// <param name="config">The validated configuration.</param>
    /// <param name="transport">A custom HTTP stack, or null for the default.</param>
    /// <param name="sleeper">Replaces the wait between retries, so tests assert backoff instead of sleeping.</param>
    public PayzumClient(
        PayzumConfig config,
        IPayzumTransport? transport = null,
        Func<TimeSpan, CancellationToken, Task>? sleeper = null)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        this.transport = transport ?? new PayzumHttpTransport();
        this.sleeper = sleeper ?? ((delay, token) => Task.Delay(delay, token));

        Payments = new PaymentsResource(this);
        Invoices = new InvoicesResource(this);
        Currencies = new CurrenciesResource(this);
        Rates = new RatesResource(this);
    }

    /// <summary>Creates a client for staging, which has isolated data and separate keys.</summary>
    /// <param name="apiKey">A staging API key.</param>
    /// <param name="transport">A custom HTTP stack, or null.</param>
    /// <param name="sleeper">Replaces the wait between retries.</param>
    /// <returns>A client pointed at staging.</returns>
    public static PayzumClient Sandbox(
        string apiKey,
        IPayzumTransport? transport = null,
        Func<TimeSpan, CancellationToken, Task>? sleeper = null) =>
        new(
            new PayzumConfig(apiKey, PayzumConfig.SandboxBaseUrl, TimeSpan.FromSeconds(30), 3),
            transport,
            sleeper);

    /// <summary>The configuration this client uses.</summary>
    public PayzumConfig Config => config;

    /// <summary>Invoices on the merchant surface.</summary>
    public PaymentsResource Payments { get; }

    /// <summary>The buyer surface.</summary>
    public InvoicesResource Invoices { get; }

    /// <summary>The platform-wide currency catalogue.</summary>
    public CurrenciesResource Currencies { get; }

    /// <summary>Estimate and minimum-amount endpoints.</summary>
    public RatesResource Rates { get; }

    /// <summary>
    /// A webhook verifier for the given signing secret.
    /// </summary>
    /// <remarks>
    /// Header names and algorithms are fixed inside the verifier; the only thing
    /// that comes from configuration is the secret, which is shown once at
    /// merchant creation or rotation and is separate from the API key.
    /// </remarks>
    /// <param name="webhookSecret">The webhook secret.</param>
    /// <returns>The verifier.</returns>
    public static WebhookVerifier Webhooks(string webhookSecret) => new(webhookSecret);

    /// <summary>
    /// Query <c>GET /v1/status</c>, unauthenticated.
    /// </summary>
    /// <remarks>
    /// Useful as a connectivity probe before blaming your own network.
    /// (<c>/health</c> exists separately for the platform's own probes and is
    /// deliberately not exposed here.)
    /// </remarks>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The status document.</returns>
    public Task<Dictionary<string, object?>> HealthAsync(CancellationToken cancellationToken = default) =>
        SendAsync(
            new RequestOptions
            {
                Method = "GET",
                Path = "/v1/status",
                Authenticated = false,
                Retryable = true,
            },
            cancellationToken);

    /// <summary>Create an invoice, retrying only when it is safe.</summary>
    /// <param name="payload">The encoded create body.</param>
    /// <param name="idempotencyKey">Supplying one makes a retry safe.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The created invoice.</returns>
    internal async Task<Dictionary<string, object?>> CreatePaymentAsync(
        IReadOnlyDictionary<string, object?> payload,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            if (idempotencyKey!.Length > 255)
            {
                throw new PayzumValidationException("idempotencyKey", "must be 1-255 characters");
            }

            headers["Idempotency-Key"] = idempotencyKey;
        }

        var created = await SendAsync(
            new RequestOptions
            {
                Method = "POST",
                Path = "/v1/payment",
                Json = payload,
                ExtraHeaders = headers,
                Authenticated = true,
                Retryable = !string.IsNullOrEmpty(idempotencyKey),
                ExactFields = PriceAmountFields,
                MinRetryDelay = TimeSpan.FromSeconds(ConsistencyWindowSeconds),
            },
            cancellationToken).ConfigureAwait(false);

        if (!created.TryGetValue("invoice_url", out var url) || url is not string text || text.Length == 0)
        {
            throw new PayzumMissingInvoiceUrlException(
                created.TryGetValue("payment_id", out var id) ? id as string : null);
        }

        return created;
    }

    internal async Task<Dictionary<string, object?>> SendAsync(
        RequestOptions options,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accept"] = "application/json",
            ["User-Agent"] = $"payzum-dotnet/{SdkVersion.Value}",
        };

        if (options.ExtraHeaders is not null)
        {
            foreach (var header in options.ExtraHeaders)
            {
                headers[header.Key] = header.Value;
            }
        }

        if (options.Authenticated)
        {
            headers["x-api-key"] = config.ApiKey;
        }

        string? body = null;
        if (options.Json is not null)
        {
            headers["Content-Type"] = "application/json";
            body = Json.EncodeExact(options.Json, options.ExactFields ?? Array.Empty<string>());
        }

        var url = config.BaseUrl.TrimEnd('/') + options.Path;
        if (options.Query is { Count: > 0 })
        {
            var pairs = new List<string>(options.Query.Count);
            foreach (var pair in options.Query)
            {
                pairs.Add(Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value));
            }

            url += "?" + string.Join("&", pairs);
        }

        var attempt = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            PayzumResponse response;

            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(config.Timeout);

                response = await transport
                    .SendAsync(new PayzumRequest(options.Method, url, headers, body), attemptCts.Token)
                    .ConfigureAwait(false);
            }
            catch (PayzumTransportException) when (options.Retryable && attempt < config.MaxRetries)
            {
                await BackoffAsync(++attempt, null, options.MinRetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException exception)
            {
                throw new PayzumTransportException(
                    $"payzum: {options.Method} {options.Path} timed out", exception);
            }

            if (response.StatusCode is >= 200 and < 300)
            {
                return response.Body.Length == 0
                    ? new Dictionary<string, object?>(StringComparer.Ordinal)
                    : Json.Decode(response.Body);
            }

            var error = ToApiException(response);

            if (!options.Retryable || !error.IsRetryable || attempt >= config.MaxRetries)
            {
                throw error;
            }

            await BackoffAsync(++attempt, error.RetryAfterSeconds, options.MinRetryDelay, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Honour Retry-After when the server sends it; otherwise exponential backoff
    /// with jitter, so a fleet does not resynchronise after a shared outage.
    /// </summary>
    /// <remarks>
    /// The delay never dips below the per-request floor (the consistency window,
    /// for creates) and never exceeds <see cref="MaxBackoffSeconds"/>, so a hostile
    /// <c>Retry-After</c> cannot park a caller for months or overflow.
    /// </remarks>
    private async Task BackoffAsync(
        int attempt,
        int? retryAfterSeconds,
        TimeSpan floor,
        CancellationToken cancellationToken)
    {
        var baseSeconds = retryAfterSeconds is > 0
            ? Math.Min(retryAfterSeconds.Value, MaxBackoffSeconds)
            : Math.Min(Math.Pow(2, attempt), MaxBackoffSeconds);

        var seconds = Math.Max(baseSeconds, floor.TotalSeconds);
        seconds = Math.Min(seconds, MaxBackoffSeconds);

        double jitter;
        lock (Jitter)
        {
            jitter = Jitter.NextDouble();
        }

        var delay = TimeSpan.FromSeconds(seconds + jitter);

        await sleeper(delay, cancellationToken).ConfigureAwait(false);
    }

    private static PayzumApiException ToApiException(PayzumResponse response)
    {
        Dictionary<string, object?> decoded;

        try
        {
            decoded = Json.Decode(response.Body);
        }
        catch (PayzumValidationException)
        {
            // A proxy error page is not an API error, but it still has to surface
            // as something typed rather than crash the caller.
            var text = response.Body.Trim();
            return new PayzumApiException(
                response.StatusCode,
                "UNKNOWN",
                text.Length == 0 ? "non-JSON error response" : text,
                retryAfterSeconds: response.RetryAfterSeconds);
        }

        var code = decoded.TryGetValue("code", out var raw) && raw is string rawCode && rawCode.Length > 0
            ? rawCode
            : "UNKNOWN";

        var message = decoded.TryGetValue("message", out var messageValue) ? messageValue as string : null;
        var slug = decoded.TryGetValue("error", out var legacy) ? legacy as string : null;

        return new PayzumApiException(
            response.StatusCode,
            code,
            message ?? "unknown API error",
            slug,
            response.RetryAfterSeconds);
    }

    internal static int ToInt(object? value) => value switch
    {
        string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) =>
            number,
        int number => number,
        long number => (int)number,
        _ => 0,
    };

    internal static string? ToStringOrNull(object? value) => value as string;

    /// <summary>An internal request description.</summary>
    /// <remarks>
    /// Settable rather than init-only: `init` needs a compiler shim on
    /// netstandard2.0, and this type is internal and never mutated after it is
    /// handed to SendAsync.
    /// </remarks>
    internal sealed class RequestOptions
    {
        public string Method { get; set; } = "GET";

        public string Path { get; set; } = "/";

        public IReadOnlyDictionary<string, string>? Query { get; set; }

        public IReadOnlyDictionary<string, object?>? Json { get; set; }

        public IReadOnlyDictionary<string, string>? ExtraHeaders { get; set; }

        public bool Authenticated { get; set; } = true;

        public bool Retryable { get; set; } = true;

        public IEnumerable<string>? ExactFields { get; set; }

        public TimeSpan MinRetryDelay { get; set; } = TimeSpan.Zero;
    }
}

/// <summary>A create succeeded but carries no checkout URL.</summary>
/// <remarks>
/// The draft still exists — the gateway may have no checkout base configured —
/// so read it by payment id instead of treating this as a total failure.
/// </remarks>
public sealed class PayzumMissingInvoiceUrlException : PayzumException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="paymentId">The payment id, when the response carried one.</param>
    public PayzumMissingInvoiceUrlException(string? paymentId)
        : base(paymentId is null
            ? "payzum: invoice has no invoice_url"
            : $"payzum: invoice has no invoice_url (payment_id {paymentId})")
    {
        PaymentId = paymentId;
    }

    /// <summary>The payment id, when the response carried one.</summary>
    public string? PaymentId { get; }
}

internal static class SdkVersion
{
    public static readonly string Value =
        typeof(SdkVersion).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
}
