# Payzum — official .NET SDK

Non-custodial crypto and stablecoin payments for .NET. The SDK owns the four
things that break payment integrations: webhook signature verification, exact
decimal amounts, the retry policy, and the status vocabulary.

**Docs** · https://merchant.payzum.com/docs  
**Site** · https://payzum.com  
**Agent index** · https://merchant.payzum.com/llms.txt

```bash
dotnet add package Payzum
```

Targets `net8.0` and `netstandard2.0`. On `net8.0` it has **no dependencies** —
`HttpClient` and the BCL are enough. On `netstandard2.0` the only package is
`System.Text.Json`, which every modern runtime already ships.

## Charge a customer

```csharp
var client = new PayzumClient(Environment.GetEnvironmentVariable("PAYZUM_API_KEY")!);

var invoice = await client.Payments.CreateAsync(new CreatePaymentParams
{
    PriceAmount   = "49.99",  // string: nothing is rounded on the way in
    PriceCurrency = "usd",
    PayCurrency   = "all",    // the buyer picks the coin on the hosted checkout
    OrderId       = "ORDER-12345",
    IpnCallbackUrl = new Uri("https://shop.example/webhooks/payzum"),
    SuccessUrl    = new Uri("https://shop.example/thanks"),
    CancelUrl     = new Uri("https://shop.example/cart"),
    IdempotencyKey = "ORDER-12345",
}, cancellationToken);

return Redirect(invoice.InvoiceUrl!);
```

Always send an `IdempotencyKey`: without one the SDK refuses to retry a create,
because a blind retry can mint a second real invoice and charge twice.

A 201 with no checkout URL throws `PayzumMissingInvoiceUrlException` and carries
the `PaymentId`, so the draft can still be read.

## Get notified when it's paid

```csharp
app.MapPost("/webhooks/payzum", async (HttpContext context, PayzumClient client) =>
{
    // Cap the unauthenticated body before reading it: the signature is checked
    // after the bytes are buffered.
    using var buffer = new MemoryStream();
    await context.Request.Body.CopyToAsync(buffer);
    if (buffer.Length > 1_048_576)
    {
        return Results.StatusCode(413);
    }

    var raw = Encoding.UTF8.GetString(buffer.ToArray());
    var headers = context.Request.Headers
        .ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);

    var verifier = PayzumClient.Webhooks(Environment.GetEnvironmentVariable("PAYZUM_WEBHOOK_SECRET")!);

    Dictionary<string, object?> payload;
    try
    {
        payload = verifier.VerifyPaymentIpn(raw, headers); // RAW bytes; never re-serialise
    }
    catch (PayzumSignatureException error)
    {
        return Results.StatusCode(error.Reason == PayzumSignatureException.MalformedPayload ? 400 : 401);
    }

    // Deduplicate on the id INSIDE the signed body, never on a header: the
    // header is not covered by the HMAC, so a captured delivery could otherwise
    // be replayed with a fresh one.
    var eventId = WebhookVerifier.EventIdFromPayload(payload);
    if (await AlreadyAppliedAsync(eventId))
    {
        return Results.Ok();
    }

    var status = PaymentStatuses.FromMerchant((string)payload["payment_status"]!);
    if (PaymentStatuses.IsPaid(status))
    {
        await FulfilAsync((string)payload["order_id"]!);
    }

    return Results.Ok();
});
```

The order is fulfilled **from the signed notification, never from the buyer's
return**. A closed tab must not lose a paid order.

## Statuses

| Merchant (`payment_status`) | Buyer (`status`) |
|---|---|
| `waiting` | `pending` |
| `partially_paid` | `partial` |
| `finished` | `paid`, **`overpaid`** |
| `expired` | `expired` |
| `failed` | `cancelled` |

`PaymentStatuses.FromMerchant` and `FromBuyer` throw `PayzumUnknownStatusException`
for anything else instead of guessing — a new value from the API must never be
treated as paid. `Payment.Status` returns null for a value this version does not
know, which is the safe default.

Five IPN event types exist, two of them security-relevant:
`wrong_token_received` and `suspicious_token_received`.

## Errors

Branch on the code, never on the message.

```csharp
try
{
    await client.Payments.GetAsync("pzi_…");
}
catch (PayzumApiException error) when (error.Code == ErrorCodes.PaymentNotFound)
{
    return NotFound();
}
catch (PayzumApiException error) when (error.IsRetryable)
{
    // RATE_LIMIT_EXCEEDED, INTERNAL_ERROR or RATE_PROVIDER_DOWN
}
catch (PayzumTransportException)
{
    // No HTTP response at all: DNS, TLS, timeout, reset. The server's state is
    // unknown, so a create is not retried after one unless it carried a key.
}
```

Exactly three of the sixteen codes are retryable, and `QUOTA_EXCEEDED` — which
arrives as a 429 — is deliberately not one of them: too many invoices are open,
so retrying makes it worse.

`Payments.ListAsync` validates `limit` (1–100), `page`, `sortBy` and `orderBy`
locally, because the server silently falls back to `created_at` for anything it
does not recognise.

## Amounts are exact

Every monetary field decodes to its exact source text, never a `double` or a
`decimal` conversion:

```csharp
var invoice = await client.Payments.GetAsync("pzi_…");
Console.WriteLine(invoice.PayAmount); // "0.123456789012345678"
```

Decoding reads each number's raw JSON text; encoding validates the literal
against a strict decimal grammar before writing it unquoted, so
`NaN`, `Infinity`, `1_000` and hex floats are rejected before anything is sent.

The buyer surface is the exact source for a settled amount:

```csharp
var status = await client.Invoices.StatusAsync("pzi_…");
Console.WriteLine($"{status.PayAmount} {status.AmountReceived}");
```

The ceiling worth knowing: the gateway casts to double before serialising, so the
merchant surface may already have lost digits upstream.

## Testing your integration

- `PayzumClient.Sandbox(key)` points at `https://staging.payzum.com`, which has
  isolated data and **separate API keys**.
- Unit tests: implement `IPayzumTransport` and pass a fake plus a sleeper
  delegate, so backoff is asserted instead of slept.
- In a host with `IHttpClientFactory`, pass the client to
  `new PayzumHttpTransport(httpClient)`.
- Contract tests: `payzum-dev/payzum-conformance` runs this SDK against a real
  HTTPS fake API and compares it with the other languages.

MIT licensed. See `llms.txt` for the one-page summary agents read first.
