using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Payzum.Tests;

/// <summary>Records requests and replays a scripted response queue.</summary>
internal sealed class FakeTransport : IPayzumTransport
{
    private readonly List<PayzumResponse> responses = new();
    private readonly List<Exception> errors = new();

    public List<PayzumRequest> Calls { get; } = new();

    public FakeTransport Respond(PayzumResponse response)
    {
        responses.Add(response);
        return this;
    }

    public FakeTransport Fail(Exception error)
    {
        errors.Add(error);
        return this;
    }

    public Task<PayzumResponse> SendAsync(PayzumRequest request, CancellationToken cancellationToken)
    {
        Calls.Add(request);

        var index = Calls.Count - 1;

        if (index < errors.Count && errors[index] is not null)
        {
            throw errors[index];
        }

        var response = index < responses.Count
            ? responses[index]
            : new PayzumResponse(200, "{}");

        return Task.FromResult(response);
    }
}

internal static class Responses
{
    private static readonly string Key = new('k', 64);

    public static PayzumResponse Json(int status, string body) => new(status, body);

    public static PayzumResponse Error(int status, string code, Dictionary<string, string>? headers = null) =>
        new(status, $"{{\"statusCode\":{status},\"code\":\"{code}\",\"message\":\"x\"}}", headers);

    public static PayzumResponse Created(string id = "pzi_x") =>
        new(201, $"{{\"payment_id\":\"{id}\",\"payment_status\":\"waiting\",\"invoice_url\":\"https://checkout.example/{id}\",\"pay_currency\":null}}");

    public static PayzumClient Client(
        IPayzumTransport transport,
        List<TimeSpan>? sleeps = null,
        string baseUrl = PayzumConfig.ProductionBaseUrl)
    {
        var config = new PayzumConfig(Key, baseUrl, TimeSpan.FromSeconds(2), 3);

        return new PayzumClient(
            config,
            transport,
            (delay, _) =>
            {
                sleeps?.Add(delay);
                return Task.CompletedTask;
            });
    }
}

public sealed class ClientTests
{
    [Fact]
    public async Task RetriesARetryableCodeAndThenSucceeds()
    {
        var transport = new FakeTransport()
            .Respond(Responses.Error(500, "INTERNAL_ERROR"))
            .Respond(Responses.Json(200, "{\"status\":\"ok\"}"));

        var client = Responses.Client(transport);

        await client.HealthAsync();

        Assert.Equal(2, transport.Calls.Count);
    }

    [Fact]
    public async Task DoesNotRetryQuotaExceededEvenThoughItIsA429()
    {
        var transport = new FakeTransport().Respond(Responses.Error(429, "QUOTA_EXCEEDED"));
        var client = Responses.Client(transport);

        var error = await Assert.ThrowsAsync<PayzumApiException>(() => client.Payments.ListAsync());

        Assert.False(error.IsRetryable);
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task RetriesRateProviderDown()
    {
        var transport = new FakeTransport()
            .Respond(Responses.Error(503, "RATE_PROVIDER_DOWN"))
            .Respond(Responses.Json(200, "{\"estimated_amount\":\"1\"}"));

        await Responses.Client(transport).Rates.EstimateAsync("10.00", "usd", "usdcmatic");

        Assert.Equal(2, transport.Calls.Count);
    }

    [Fact]
    public async Task HonoursRetryAfterOverBackoff()
    {
        var sleeps = new List<TimeSpan>();
        var transport = new FakeTransport()
            .Respond(Responses.Error(429, "RATE_LIMIT_EXCEEDED", new Dictionary<string, string> { ["Retry-After"] = "60" }))
            .Respond(Responses.Json(200, "{\"status\":\"ok\"}"));

        await Responses.Client(transport, sleeps).HealthAsync();

        Assert.True(sleeps[0] >= TimeSpan.FromSeconds(60), $"slept {sleeps[0]}");
    }

    [Fact]
    public async Task ClampsAnAbsurdRetryAfter()
    {
        var sleeps = new List<TimeSpan>();
        var transport = new FakeTransport()
            .Respond(Responses.Error(429, "RATE_LIMIT_EXCEEDED", new Dictionary<string, string> { ["Retry-After"] = "999999999999" }))
            .Respond(Responses.Json(200, "{\"status\":\"ok\"}"));

        await Responses.Client(transport, sleeps).HealthAsync();

        Assert.InRange(sleeps[0], TimeSpan.Zero, TimeSpan.FromSeconds(61));
    }

    [Fact]
    public async Task NeverRetriesACreateWithoutAnIdempotencyKey()
    {
        var sleeps = new List<TimeSpan>();
        var transport = new FakeTransport().Respond(Responses.Error(500, "INTERNAL_ERROR"));
        var client = Responses.Client(transport, sleeps);

        await Assert.ThrowsAsync<PayzumApiException>(() => client.Payments.CreateAsync(new CreatePaymentParams
        {
            PriceAmount = "1.00",
            PriceCurrency = "usd",
            PayCurrency = "all",
        }));

        Assert.Single(transport.Calls);
        Assert.Empty(sleeps);
    }

    [Fact]
    public async Task RetriesACreateWithAKeyAfterTheConsistencyWindow()
    {
        var sleeps = new List<TimeSpan>();
        var transport = new FakeTransport()
            .Respond(Responses.Error(500, "INTERNAL_ERROR"))
            .Respond(Responses.Created());

        await Responses.Client(transport, sleeps).Payments.CreateAsync(new CreatePaymentParams
        {
            PriceAmount = "1.00",
            PriceCurrency = "usd",
            PayCurrency = "all",
            IdempotencyKey = "order-1",
        });

        Assert.Equal(2, transport.Calls.Count);
        Assert.Equal("order-1", transport.Calls[0].Headers["Idempotency-Key"]);
        Assert.True(sleeps[0] >= TimeSpan.FromSeconds(60), $"slept {sleeps[0]}");
        Assert.Equal(transport.Calls[0].Body, transport.Calls[1].Body);
    }

    [Fact]
    public async Task DoesNotRetryATransportFailureOnCreate()
    {
        var transport = new FakeTransport().Fail(new PayzumTransportException("timeout"));
        var client = Responses.Client(transport);

        await Assert.ThrowsAsync<PayzumTransportException>(() => client.Payments.CreateAsync(new CreatePaymentParams
        {
            PriceAmount = "1.00",
            PriceCurrency = "usd",
            PayCurrency = "all",
        }));

        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task SurfacesANonJsonErrorAsATypedError()
    {
        var transport = new FakeTransport().Respond(new PayzumResponse(502, "<html>bad gateway</html>"));
        var client = Responses.Client(transport);

        var error = await Assert.ThrowsAsync<PayzumApiException>(() => client.Payments.GetAsync("x"));

        Assert.Equal(502, error.StatusCode);
        Assert.Equal("UNKNOWN", error.Code);
    }

    [Fact]
    public async Task SurfacesAnUnknownCodeInsteadOfSwallowingIt()
    {
        var transport = new FakeTransport().Respond(Responses.Error(400, "SOMETHING_NEW"));
        var client = Responses.Client(transport);

        var error = await Assert.ThrowsAsync<PayzumApiException>(() => client.Payments.GetAsync("x"));

        Assert.Equal("SOMETHING_NEW", error.Code);
        Assert.False(error.IsKnownCode);
    }

    [Fact]
    public async Task ReadsTheBuyerLegacySlugFromTheWire()
    {
        var transport = new FakeTransport().Respond(new PayzumResponse(
            404, "{\"statusCode\":404,\"code\":\"PAYMENT_NOT_FOUND\",\"error\":\"invalid_invoice_id\",\"message\":\"nope\"}"));
        var client = Responses.Client(transport);

        var error = await Assert.ThrowsAsync<PayzumApiException>(() => client.Payments.GetAsync("x"));

        Assert.Equal("invalid_invoice_id", error.LegacySlug);
    }

    [Fact]
    public async Task PublicEndpointsSendNoApiKeyAndGetsSendNoContentType()
    {
        var transport = new FakeTransport().Respond(Responses.Json(200, "{\"status\":\"ok\"}"));
        var client = Responses.Client(transport);

        await client.HealthAsync();

        Assert.False(transport.Calls[0].Headers.ContainsKey("x-api-key"));
        Assert.False(transport.Calls[0].Headers.ContainsKey("Content-Type"));
        Assert.EndsWith("/v1/status", transport.Calls[0].Url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdentifiesItselfInTheUserAgent()
    {
        var transport = new FakeTransport().Respond(Responses.Json(200, "{\"status\":\"ok\"}"));
        var client = Responses.Client(transport);

        await client.HealthAsync();

        Assert.StartsWith("payzum-dotnet/", transport.Calls[0].Headers["User-Agent"], StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAShortKeyPlainHttpASubSecondTimeoutAndANegativeBudget()
    {
        Assert.Throws<PayzumValidationException>(() => new PayzumConfig("too-short"));
        _ = new PayzumConfig(new string('k', 32));

        Assert.Throws<PayzumValidationException>(() =>
            new PayzumConfig(new string('k', 64), "http://merchant.payzum.com", TimeSpan.FromSeconds(30), 3));

        Assert.Throws<PayzumValidationException>(() =>
            new PayzumConfig(new string('k', 64), PayzumConfig.ProductionBaseUrl, TimeSpan.FromMilliseconds(500), 3));

        Assert.Throws<PayzumValidationException>(() =>
            new PayzumConfig(new string('k', 64), PayzumConfig.ProductionBaseUrl, TimeSpan.FromSeconds(30), -1));
    }

    [Fact]
    public void SandboxPointsAtStaging()
    {
        var client = PayzumClient.Sandbox(new string('k', 64));

        Assert.Equal(PayzumConfig.SandboxBaseUrl, client.Config.BaseUrl);
        Assert.Equal(60, PayzumClient.ConsistencyWindowSeconds);
    }

    [Fact]
    public async Task ReportsACreateWithoutACheckoutUrl()
    {
        var transport = new FakeTransport().Respond(
            Responses.Json(201, "{\"payment_id\":\"pzi_x\",\"payment_status\":\"waiting\",\"invoice_url\":null}"));

        var error = await Assert.ThrowsAsync<PayzumMissingInvoiceUrlException>(() =>
            Responses.Client(transport).Payments.CreateAsync(new CreatePaymentParams
            {
                PriceAmount = "1",
                PriceCurrency = "usd",
                PayCurrency = "all",
            }));

        Assert.Equal("pzi_x", error.PaymentId);
    }

    [Fact]
    public async Task ListValidatesItsArgumentsLocally()
    {
        var client = Responses.Client(new FakeTransport());

        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.ListAsync(limit: 0));
        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.ListAsync(limit: 101));
        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.ListAsync(page: -1));
        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.ListAsync(sortBy: "nonsense"));
        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.ListAsync(orderBy: "sideways"));
    }

    [Fact]
    public async Task CreateGuardsRejectInputTheApiWouldReject()
    {
        var client = Responses.Client(new FakeTransport());

        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.CreateAsync(new CreatePaymentParams
        {
            PriceAmount = "49.99",
            PriceCurrency = "usd",
            PayCurrency = "all",
            PricingMode = "direct",
        }));

        foreach (var amount in new[] { "0", "0.00", "NaN", "Infinity", "-1", "1_000", "0x1p-2" })
        {
            await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.CreateAsync(new CreatePaymentParams
            {
                PriceAmount = amount,
                PriceCurrency = "usd",
                PayCurrency = "all",
            }));
        }

        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Payments.CreateAsync(new CreatePaymentParams
        {
            PriceAmount = "1",
            PriceCurrency = "usd",
            PayCurrency = "all",
            IpnCallbackUrl = new Uri("http://insecure.example/hook"),
        }));
    }
}

public sealed class ResourceTests
{
    [Fact]
    public async Task ReadsCurrenciesDetailedAndCaches()
    {
        var transport = new FakeTransport().Respond(Responses.Json(200,
            "{\"currencies\":[],\"currencies_detailed\":[{\"code\":\"usdcmatic\",\"symbol\":\"usdc\",\"chain\":\"matic\",\"min_amount_usd\":\"2\",\"decimals\":\"6\"}]}"));

        var client = Responses.Client(transport);

        var list = await client.Currencies.ListAsync();
        var found = await client.Currencies.FindAsync("usdcmatic");

        Assert.Single(list);
        Assert.NotNull(found);
        Assert.Equal("matic", found!.Network);
        Assert.Equal("usdc", found.Symbol);
        Assert.Equal("2", found.MinAmountUsd);

        // Cached: the second call must not hit the transport.
        Assert.Single(transport.Calls);
        Assert.False(transport.Calls[0].Headers.ContainsKey("x-api-key"));

        client.Currencies.Invalidate();
        await client.Currencies.ListAsync();
        Assert.Equal(2, transport.Calls.Count);
    }

    [Fact]
    public async Task MapsTheCamelCaseBuyerSurface()
    {
        var transport = new FakeTransport().Respond(Responses.Json(200,
            "{\"id\":\"pzi_aaaaaaaaaaaaaaaaaaaaaaaa\",\"status\":\"overpaid\",\"payAmount\":\"49.99\",\"payCurrency\":\"usdcmatic\",\"amountReceived\":\"50.00\"}"));

        var invoice = await Responses.Client(transport).Invoices.StatusAsync("pzi_aaaaaaaaaaaaaaaaaaaaaaaa");

        Assert.Equal(PaymentStatus.Finished, invoice.Status);
        Assert.Equal("49.99", invoice.PayAmount);
        Assert.Equal("50.00", invoice.AmountReceived);
        Assert.False(transport.Calls[0].Headers.ContainsKey("x-api-key"));
    }

    [Fact]
    public async Task RejectsAMalformedInvoiceIdAndAnUnknownStatus()
    {
        var client = Responses.Client(new FakeTransport());

        foreach (var id in new[] { "not-an-id", "pzi_short", "pzi_UPPERaaaaaaaaaaaaaaaaaaaa" })
        {
            await Assert.ThrowsAsync<PayzumValidationException>(() => client.Invoices.StatusAsync(id));
        }

        var transport = new FakeTransport().Respond(Responses.Json(200, "{\"status\":\"teleported\"}"));
        await Assert.ThrowsAsync<PayzumUnknownStatusException>(() =>
            Responses.Client(transport).Invoices.StatusAsync("pzi_aaaaaaaaaaaaaaaaaaaaaaaa"));
    }

    [Fact]
    public async Task ParsesThePaginationEnvelope()
    {
        var transport = new FakeTransport().Respond(Responses.Json(200,
            "{\"data\":[{\"payment_id\":\"pzi_a\"}],\"limit\":10,\"page\":0,\"pagesCount\":2,\"total\":2}"));

        var page = await Responses.Client(transport).Payments.ListAsync();

        Assert.Single(page.Items);
        Assert.Equal(2, page.Total);
        Assert.Equal(2, page.PagesCount);
        Assert.Equal(10, page.Limit);
    }

    [Fact]
    public async Task RatesArePublicAndValidated()
    {
        var transport = new FakeTransport()
            .Respond(Responses.Json(200, "{\"estimated_amount\":\"1\"}"))
            .Respond(Responses.Json(200, "{\"min_amount\":\"2\"}"));

        var client = Responses.Client(transport);

        Assert.Equal("1", (await client.Rates.EstimateAsync("49.99", "usd", "usdcmatic"))["estimated_amount"]);
        Assert.Equal("2", (await client.Rates.MinAmountAsync("usd", "usdcmatic"))["min_amount"]);
        Assert.False(transport.Calls[0].Headers.ContainsKey("x-api-key"));

        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Rates.EstimateAsync("NaN", "usd", "usdcmatic"));
        await Assert.ThrowsAsync<PayzumValidationException>(() => client.Rates.MinAmountAsync(string.Empty, "usdcmatic"));
    }
}

public sealed class StatusAndErrorTests
{
    [Fact]
    public void MapsBothSurfacesAndRejectsUnknownValues()
    {
        Assert.Equal(PaymentStatus.Finished, PaymentStatuses.FromMerchant("finished"));
        Assert.Throws<PayzumUnknownStatusException>(() => PaymentStatuses.FromMerchant("unconfirmed"));
        Assert.Throws<PayzumUnknownStatusException>(() => PaymentStatuses.FromMerchant("overpaid"));

        Assert.Equal(PaymentStatus.Waiting, PaymentStatuses.FromBuyer("pending"));
        Assert.Equal(PaymentStatus.PartiallyPaid, PaymentStatuses.FromBuyer("partial"));
        Assert.Equal(PaymentStatus.Finished, PaymentStatuses.FromBuyer("paid"));
        Assert.Equal(PaymentStatus.Finished, PaymentStatuses.FromBuyer("overpaid"));
        Assert.Equal(PaymentStatus.Failed, PaymentStatuses.FromBuyer("cancelled"));
        Assert.Throws<PayzumUnknownStatusException>(() => PaymentStatuses.FromBuyer("teleported"));

        Assert.True(PaymentStatuses.IsPaid(PaymentStatus.Finished));
        Assert.False(PaymentStatuses.IsPaid(PaymentStatus.PartiallyPaid));
        Assert.True(PaymentStatuses.IsTerminal(PaymentStatus.Finished));
        Assert.False(PaymentStatuses.IsTerminal(PaymentStatus.Waiting));
        Assert.Equal("partially_paid", PaymentStatuses.ToWire(PaymentStatus.PartiallyPaid));
        Assert.Equal(5, PaymentStatuses.All.Count);
    }

    [Fact]
    public void DefinesSixteenCodesWithExactlyThreeRetryable()
    {
        Assert.Equal(16, ErrorCodes.All.Count);
        Assert.Equal(3, new[] { "RATE_LIMIT_EXCEEDED", "INTERNAL_ERROR", "RATE_PROVIDER_DOWN" }
            .Count(code => ErrorCodes.IsRetryable(code)));
        Assert.False(ErrorCodes.IsRetryable("QUOTA_EXCEEDED"));
        Assert.False(ErrorCodes.IsKnown("SOMETHING_NEW"));
    }

    [Fact]
    public void AnApiErrorReportsItsCodeAndLegacySlug()
    {
        var error = new PayzumApiException(404, "PAYMENT_NOT_FOUND", "not found", "not_found");

        Assert.Equal("payzum: 404 PAYMENT_NOT_FOUND: not found", error.Message);
        Assert.True(error.IsKnownCode);
        Assert.False(error.IsRetryable);
        Assert.Equal("not_found", error.LegacySlug);
    }
}
