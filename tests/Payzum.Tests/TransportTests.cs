using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Payzum.Tests;

/// <summary>
/// The transport is the only component that touches a socket, so it is tested
/// against a real HTTP server on loopback rather than a fake.
/// </summary>
public sealed class TransportTests : IAsyncLifetime
{
    private HttpListener listener = new();
    private Task? serving;
    private string url = string.Empty;

    public Task InitializeAsync()
    {
        // A free port, chosen by the OS.
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        url = $"http://127.0.0.1:{port}/";
        listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();

        serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;

                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                switch (context.Request.Url!.AbsolutePath)
                {
                    case "/ok":
                        await WriteAsync(context, 200, "{\"status\":\"ok\"}").ConfigureAwait(false);
                        break;
                    case "/error":
                        await WriteAsync(context, 400,
                            "{\"statusCode\":400,\"code\":\"INVALID_REQUEST\",\"message\":\"nope\"}").ConfigureAwait(false);
                        break;
                    case "/redirect":
                        context.Response.StatusCode = 302;
                        context.Response.RedirectLocation = url + "ok";
                        context.Response.Close();
                        break;
                    case "/slow":
                        await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                        await WriteAsync(context, 200, "{}").ConfigureAwait(false);
                        break;
                    case "/huge":
                        await WriteHugeAsync(context).ConfigureAwait(false);
                        break;
                    default:
                        await WriteAsync(context, 404, "{}").ConfigureAwait(false);
                        break;
                }
            }
        });

        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        listener.Stop();
        listener.Close();
        return Task.CompletedTask;
    }

    private static async Task WriteAsync(HttpListenerContext context, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        context.Response.Close();
    }

    private static async Task WriteHugeAsync(HttpListenerContext context)
    {
        context.Response.StatusCode = 200;
        context.Response.SendChunked = true;

        var chunk = new byte[1 << 20];
        for (var index = 0; index < 10; index++)
        {
            await context.Response.OutputStream.WriteAsync(chunk).ConfigureAwait(false);
        }

        context.Response.Close();
    }

    private static PayzumRequest Request(string path, string method = "GET", string? body = null) =>
        new(method, "http://127.0.0.1:1/" + path, new Dictionary<string, string> { ["Accept"] = "application/json" }, body);

    private PayzumRequest LocalRequest(string path, string method = "GET", string? body = null) =>
        new(method, url + path, new Dictionary<string, string> { ["Accept"] = "application/json" }, body);

    [Fact]
    public async Task SendsAndReturnsTheBodyVerbatim()
    {
        var transport = new PayzumHttpTransport();

        var response = await transport.SendAsync(LocalRequest("ok"), CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("{\"status\":\"ok\"}", response.Body);
    }

    [Fact]
    public async Task ReturnsNonSuccessResponsesWithoutThrowing()
    {
        var transport = new PayzumHttpTransport();

        var response = await transport.SendAsync(LocalRequest("error"), CancellationToken.None);

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("INVALID_REQUEST", response.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NeverFollowsARedirect()
    {
        var transport = new PayzumHttpTransport();

        var response = await transport.SendAsync(LocalRequest("redirect"), CancellationToken.None);

        // Following it would replay the API key at whatever host the redirect
        // names.
        Assert.Equal(302, response.StatusCode);
    }

    [Fact]
    public async Task RejectsAnOversizedBody()
    {
        var transport = new PayzumHttpTransport();

        await Assert.ThrowsAsync<PayzumTransportException>(() =>
            transport.SendAsync(LocalRequest("huge"), CancellationToken.None));
    }

    [Fact]
    public async Task ReportsATimeoutAsATransportFailure()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var transport = new PayzumHttpTransport();
        var request = new PayzumRequest("GET", url + "slow", new Dictionary<string, string>(), null);

        await Assert.ThrowsAsync<PayzumTransportException>(() =>
            transport.SendAsync(request, cts.Token));
    }

    [Fact]
    public async Task ReportsAnUnreachableHostAsATransportFailure()
    {
        var transport = new PayzumHttpTransport();

        await Assert.ThrowsAsync<PayzumTransportException>(() =>
            transport.SendAsync(Request("ok"), CancellationToken.None));
    }

    [Fact]
    public async Task AcceptsACallerSuppliedClient()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var transport = new PayzumHttpTransport(http);

        var response = await transport.SendAsync(LocalRequest("ok"), CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
    }

    [Fact]
    public void ResponseAccessorsAreUsable()
    {
        var response = new PayzumResponse(201, "{}", new Dictionary<string, string>
        {
            ["x-payzum-idempotent-replay"] = "true",
            ["Retry-After"] = "42",
        });

        Assert.True(response.IsIdempotentReplay);
        Assert.Equal(42, response.RetryAfterSeconds);

        var noHint = new PayzumResponse(200, "{}");
        Assert.Null(noHint.RetryAfterSeconds);
        Assert.False(noHint.IsIdempotentReplay);

        var nonsense = new PayzumResponse(429, "{}", new Dictionary<string, string> { ["Retry-After"] = "soon" });
        Assert.Null(nonsense.RetryAfterSeconds);
    }

    [Fact]
    public void AResponseWithoutHeadersDropsTheBodyNull()
    {
        var response = new PayzumResponse(200, null!);

        Assert.Equal(string.Empty, response.Body);
        Assert.Empty(response.Headers);
    }
}

/// <summary>The model mapping is where a renamed field would go unnoticed.</summary>
public sealed class ModelTests
{
    [Fact]
    public void PaymentReadsEveryDocumentedField()
    {
        var payment = new Payment(new Dictionary<string, object?>
        {
            ["payment_id"] = "pzi_x",
            ["payment_status"] = "finished",
            ["pay_address"] = "0xabc",
            ["price_amount"] = "49.99",
            ["price_currency"] = "usd",
            ["pay_amount"] = "49.99",
            ["pay_currency"] = "usdcmatic",
            ["actually_paid"] = "49.99",
            ["amount_received"] = "49.99",
            ["order_id"] = "123-efgh1234",
            ["invoice_url"] = "https://checkout.example/x",
            ["network"] = "matic",
        });

        Assert.Equal("pzi_x", payment.PaymentId);
        Assert.Equal("finished", payment.WireStatus);
        Assert.Equal(PaymentStatus.Finished, payment.Status);
        Assert.Equal("0xabc", payment.PayAddress);
        Assert.Equal("49.99", payment.PriceAmount);
        Assert.Equal("usd", payment.PriceCurrency);
        Assert.Equal("usdcmatic", payment.PayCurrency);
        Assert.Equal("49.99", payment.ActuallyPaid);
        Assert.Equal("49.99", payment.AmountReceived);
        Assert.Equal("123-efgh1234", payment.OrderId);
        Assert.Equal("https://checkout.example/x", payment.InvoiceUrl);
        Assert.Equal("matic", payment.Network);
    }

    [Fact]
    public void PaymentStatusIsNullForAValueThisVersionDoesNotKnow()
    {
        var payment = new Payment(new Dictionary<string, object?> { ["payment_status"] = "settled_by_magic" });

        Assert.Null(payment.Status);
    }

    [Fact]
    public void BuyerInvoiceReadsTheCamelCaseSurface()
    {
        var invoice = new BuyerInvoice("pzi_x", PaymentStatus.Finished, new Dictionary<string, object?>
        {
            ["payAddress"] = "0xabc",
            ["payAmount"] = "49.99",
            ["payCurrency"] = "usdcmatic",
            ["priceAmount"] = "49.99",
            ["priceCurrency"] = "usd",
            ["amountReceived"] = "50.00",
            ["amountRemaining"] = "0",
            ["expiresAt"] = "2026-12-01T12:00:00Z",
            ["paidAt"] = "2026-12-01T11:55:00Z",
        });

        Assert.Equal("0xabc", invoice.PayAddress);
        Assert.Equal("49.99", invoice.PayAmount);
        Assert.Equal("usdcmatic", invoice.PayCurrency);
        Assert.Equal("50.00", invoice.AmountReceived);
        Assert.Equal("0", invoice.AmountRemaining);
        Assert.Equal("2026-12-01T12:00:00Z", invoice.ExpiresAt);
        Assert.Equal("2026-12-01T11:55:00Z", invoice.PaidAt);
    }

    [Fact]
    public void CurrencyReadsTheDetailedFields()
    {
        var currency = new Currency(new Dictionary<string, object?>
        {
            ["code"] = "usdcmatic",
            ["symbol"] = "usdc",
            ["chain"] = "matic",
            ["standard"] = "erc20",
            ["min_amount_usd"] = "2",
            ["decimals"] = "6",
            ["contract_address"] = "0x2791",
        });

        Assert.Equal("usdcmatic", currency.Code);
        Assert.Equal("usdc", currency.Symbol);
        Assert.Equal("matic", currency.Network);
        Assert.Equal("erc20", currency.Standard);
        Assert.Equal("2", currency.MinAmountUsd);
        Assert.Equal("6", currency.Decimals);
        Assert.Equal("0x2791", currency.ContractAddress);
    }

    [Fact]
    public void PaymentPageIgnoresRowsThatAreNotObjects()
    {
        var page = new PaymentPage(new Dictionary<string, object?>
        {
            ["data"] = new List<object?> { new Dictionary<string, object?> { ["payment_id"] = "pzi_a" }, "not-an-object" },
            ["limit"] = "10",
            ["page"] = "0",
            ["pagesCount"] = "1",
            ["total"] = "1",
        });

        Assert.Single(page.Items);
        Assert.Equal(10, page.Limit);
        Assert.Equal(1, page.PagesCount);
    }

    [Fact]
    public async Task FindReturnsNullWhenTheCatalogueHasNoMatch()
    {
        var transport = new FakeTransport().Respond(Responses.Json(200,
            "{\"currencies_detailed\":[{\"code\":\"usdcmatic\",\"chain\":\"matic\"}]}"));

        var client = Responses.Client(transport);

        Assert.Null(await client.Currencies.FindAsync("nope"));
        Assert.NotNull(await client.Currencies.FindAsync("usdcmatic"));
    }

    [Fact]
    public void DisposeIsSafeOnTheCurrencyCatalogue()
    {
        var client = Responses.Client(new FakeTransport());

        client.Currencies.Dispose();
    }
}
