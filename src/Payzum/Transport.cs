using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Payzum;

/// <summary>
/// The seam between the SDK and the network.
/// </summary>
/// <remarks>
/// Exists so callers can supply their own <see cref="HttpClient"/> — one with a
/// proxy, a custom handler, or <c>IHttpClientFactory</c> rotation — and so tests
/// run without sockets. A payment SDK with no dependencies is a smaller
/// supply-chain surface, which matters more here than a fluent HTTP library.
/// </remarks>
public interface IPayzumTransport
{
    /// <summary>Perform the request and return the raw response.</summary>
    /// <param name="request">The request to send.</param>
    /// <param name="cancellationToken">Cancels the attempt, including the body read.</param>
    /// <returns>The raw response.</returns>
    /// <exception cref="PayzumTransportException">No response came back at all.</exception>
    Task<PayzumResponse> SendAsync(PayzumRequest request, CancellationToken cancellationToken);
}

/// <summary>A request to send.</summary>
public sealed class PayzumRequest
{
    /// <summary>Creates a request.</summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="url">Absolute URL, query string included.</param>
    /// <param name="headers">Headers to send.</param>
    /// <param name="body">Encoded JSON body, or null.</param>
    public PayzumRequest(string method, string url, IReadOnlyDictionary<string, string> headers, string? body)
    {
        Method = method;
        Url = url;
        Headers = headers;
        Body = body;
    }

    /// <summary>HTTP method.</summary>
    public string Method { get; }

    /// <summary>Absolute URL, query string included.</summary>
    public string Url { get; }

    /// <summary>Headers to send.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>Encoded JSON body, or null.</summary>
    public string? Body { get; }
}

/// <summary>A raw HTTP response. The body stays text so signatures survive.</summary>
public sealed class PayzumResponse
{
    /// <summary>Creates a response.</summary>
    /// <param name="statusCode">HTTP status.</param>
    /// <param name="body">The body, exactly as received.</param>
    /// <param name="headers">Response headers, names compared case-insensitively.</param>
    public PayzumResponse(int statusCode, string body, IReadOnlyDictionary<string, string>? headers = null)
    {
        StatusCode = statusCode;
        Body = body ?? string.Empty;
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (headers is not null)
        {
            foreach (var header in headers)
            {
                copy[header.Key] = header.Value;
            }
        }

        Headers = copy;
    }

    /// <summary>HTTP status.</summary>
    public int StatusCode { get; }

    /// <summary>The body, exactly as received.</summary>
    public string Body { get; }

    /// <summary>Response headers, names compared case-insensitively.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>Seconds the server asked us to wait, when it said so.</summary>
    public int? RetryAfterSeconds =>
        Headers.TryGetValue("Retry-After", out var value)
        && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
        && seconds >= 0
            ? seconds
            : null;

    /// <summary>Set only when the API replayed an earlier idempotent request.</summary>
    public bool IsIdempotentReplay =>
        Headers.TryGetValue("x-payzum-idempotent-replay", out var value)
        && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The default transport: <see cref="HttpClient"/>.</summary>
public sealed class PayzumHttpTransport : IPayzumTransport
{
    private const int MaxBodyBytes = 8 * 1024 * 1024;

    private readonly HttpClient client;

    /// <summary>Creates the transport around a client.</summary>
    /// <remarks>
    /// Pass a client from <c>IHttpClientFactory</c> in a hosted application.
    /// Redirects are never followed: a redirect on an authenticated call would
    /// replay the API key at whatever host it names.
    /// </remarks>
    /// <param name="client">The HTTP client to use.</param>
    public PayzumHttpTransport(HttpClient? client = null)
    {
        this.client = client ?? new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false });
    }

    /// <inheritdoc />
    public async Task<PayzumResponse> SendAsync(PayzumRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);

        foreach (var header in request.Headers)
        {
            if (!message.Headers.TryAddWithoutValidation(header.Key, header.Value))
            {
                // Content headers are not on the request message.
                message.Content ??= new StringContent(request.Body ?? string.Empty);
                _ = message.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        if (request.Body is not null && message.Content is null)
        {
            message.Content = new StringContent(request.Body);
        }

        try
        {
            using var response = await client
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            var bytes = await ReadCappedAsync(response, cancellationToken).ConfigureAwait(false);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers)
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }

            foreach (var header in response.Content.Headers)
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }

            return new PayzumResponse((int)response.StatusCode, bytes, headers);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new PayzumTransportException(
                $"payzum: {request.Method} {request.Url} cancelled", exception);
        }
        catch (OperationCanceledException exception)
        {
            // HttpClient reports its own timeout as a cancellation.
            throw new PayzumTransportException(
                $"payzum: {request.Method} {request.Url} timed out", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new PayzumTransportException(
                $"payzum: {request.Method} {request.Url}: {exception.Message}", exception);
        }
    }

    private static async Task<string> ReadCappedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
#if NET8_0_OR_GREATER
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;

        while (true)
        {
#if NET8_0_OR_GREATER
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
#else
            var read = await stream.ReadAsync(chunk, 0, chunk.Length, cancellationToken).ConfigureAwait(false);
#endif
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > MaxBodyBytes)
            {
                throw new PayzumTransportException("payzum: response body exceeds 8 MiB");
            }

            buffer.Write(chunk, 0, read);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
