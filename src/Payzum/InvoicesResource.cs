using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Payzum;

/// <summary>The buyer surface.</summary>
/// <remarks>
/// Its amounts are decimal strings end to end, which is what makes it the exact
/// source for a settled amount: the merchant surface may already have lost digits
/// upstream, because the gateway casts to double before serialising.
/// </remarks>
public sealed class InvoicesResource
{
    private static readonly Regex InvoiceId = new(
        @"^pzi_[a-z0-9]{24,32}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly PayzumClient client;

    internal InvoicesResource(PayzumClient client) => this.client = client;

    /// <summary>Read <c>GET /v1/invoices/{id}/status</c>. Unauthenticated.</summary>
    /// <param name="paymentId">A Payzum payment id (<c>pzi_…</c>).</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The buyer-surface view.</returns>
    /// <exception cref="PayzumValidationException">The id is not shaped like a payment id.</exception>
    /// <exception cref="PayzumUnknownStatusException">The API sent a status this version does not know.</exception>
    public async Task<BuyerInvoice> StatusAsync(string paymentId, CancellationToken cancellationToken = default)
    {
        if (paymentId is null || !InvoiceId.IsMatch(paymentId))
        {
            throw new PayzumValidationException(
                "paymentId", "must look like \"pzi_\" followed by 24-32 lowercase alphanumerics");
        }

        var document = await client.SendAsync(
            new PayzumClient.RequestOptions
            {
                Method = "GET",
                Path = "/v1/invoices/" + Uri.EscapeDataString(paymentId) + "/status",
                Authenticated = false,
            },
            cancellationToken).ConfigureAwait(false);

        var wireStatus = PayzumClient.ToStringOrNull(Fields.Get(document, "status")) ?? string.Empty;
        var status = PaymentStatuses.FromBuyer(wireStatus);

        var id = PayzumClient.ToStringOrNull(Fields.Get(document, "id"));
        if (string.IsNullOrEmpty(id))
        {
            id = paymentId;
        }

        return new BuyerInvoice(id!, status, document);
    }
}

/// <summary>The buyer-surface view of an invoice.</summary>
/// <remarks>
/// The buyer surface is camelCase on the wire, unlike the merchant surface, and
/// its amounts are decimal strings — which is the whole reason to read it.
/// </remarks>
public sealed class BuyerInvoice
{
    internal BuyerInvoice(string id, PaymentStatus status, Dictionary<string, object?> raw)
    {
        Id = id;
        Status = status;
        PayAddress = PayzumClient.ToStringOrNull(Fields.Get(raw, "payAddress"));
        PayAmount = PayzumClient.ToStringOrNull(Fields.Get(raw, "payAmount"));
        PayCurrency = PayzumClient.ToStringOrNull(Fields.Get(raw, "payCurrency"));
        PriceAmount = PayzumClient.ToStringOrNull(Fields.Get(raw, "priceAmount"));
        PriceCurrency = PayzumClient.ToStringOrNull(Fields.Get(raw, "priceCurrency"));
        AmountReceived = PayzumClient.ToStringOrNull(Fields.Get(raw, "amountReceived"));
        AmountRemaining = PayzumClient.ToStringOrNull(Fields.Get(raw, "amountRemaining"));
        ExpiresAt = PayzumClient.ToStringOrNull(Fields.Get(raw, "expiresAt"));
        PaidAt = PayzumClient.ToStringOrNull(Fields.Get(raw, "paidAt"));
        Raw = raw;
    }

    /// <summary>The payment id.</summary>
    public string Id { get; }

    /// <summary>The canonical status.</summary>
    public PaymentStatus Status { get; }

    /// <summary>The deposit address.</summary>
    public string? PayAddress { get; }

    /// <summary>The amount to pay, as an exact decimal string.</summary>
    public string? PayAmount { get; }

    /// <summary>The asset to pay.</summary>
    public string? PayCurrency { get; }

    /// <summary>The price, as an exact decimal string.</summary>
    public string? PriceAmount { get; }

    /// <summary>The price currency.</summary>
    public string? PriceCurrency { get; }

    /// <summary>What has arrived, as an exact decimal string.</summary>
    public string? AmountReceived { get; }

    /// <summary>What is still owed, as an exact decimal string.</summary>
    public string? AmountRemaining { get; }

    /// <summary>When the invoice expires, ISO 8601.</summary>
    public string? ExpiresAt { get; }

    /// <summary>When it was paid, ISO 8601.</summary>
    public string? PaidAt { get; }

    /// <summary>Every field the API returned.</summary>
    public IReadOnlyDictionary<string, object?> Raw { get; }
}

/// <summary>One (asset, chain) pair from the catalogue.</summary>
/// <remarks>
/// Always the detailed form. The flat <c>currencies</c> array loses the chain, so
/// <c>eth</c> appears four times — Arbitrum, Base, Ethereum, Optimism — with no
/// way to tell them apart.
/// </remarks>
public sealed class Currency
{
    internal Currency(Dictionary<string, object?> raw)
    {
        Code = PayzumClient.ToStringOrNull(Fields.Get(raw, "code"));
        Symbol = PayzumClient.ToStringOrNull(Fields.Get(raw, "symbol"));
        Network = PayzumClient.ToStringOrNull(Fields.Get(raw, "chain"));
        Standard = PayzumClient.ToStringOrNull(Fields.Get(raw, "standard"));
        MinAmountUsd = PayzumClient.ToStringOrNull(Fields.Get(raw, "min_amount_usd"));
        Decimals = PayzumClient.ToStringOrNull(Fields.Get(raw, "decimals"));
        ContractAddress = PayzumClient.ToStringOrNull(Fields.Get(raw, "contract_address"));
    }

    /// <summary>The NP code, for example <c>usdcmatic</c>.</summary>
    public string? Code { get; }

    /// <summary>The bare symbol, for example <c>usdc</c>.</summary>
    public string? Symbol { get; }

    /// <summary>The chain.</summary>
    public string? Network { get; }

    /// <summary>The token standard, when there is one.</summary>
    public string? Standard { get; }

    /// <summary>The minimum in USD.</summary>
    public string? MinAmountUsd { get; }

    /// <summary>The asset's decimals.</summary>
    public string? Decimals { get; }

    /// <summary>The contract address, null for a native asset.</summary>
    public string? ContractAddress { get; }
}

/// <summary>The platform-wide catalogue.</summary>
/// <remarks>
/// It is not a merchant's allowlist: no endpoint exposes that outside a draft, so
/// an integration must not build its own coin picker from this list.
/// </remarks>
public sealed class CurrenciesResource : IDisposable
{
    private readonly PayzumClient client;
    private readonly SemaphoreSlim gate = new(1, 1);
    private IReadOnlyList<Currency>? cached;

    internal CurrenciesResource(PayzumClient client) => this.client = client;

    /// <summary>The catalogue, cached for the life of the client.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Every (asset, chain) pair.</returns>
    public async Task<IReadOnlyList<Currency>> ListAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (cached is not null)
            {
                return cached;
            }

            var document = await client.SendAsync(
                new PayzumClient.RequestOptions
                {
                    Method = "GET",
                    Path = "/v1/currencies",
                    Authenticated = false,
                },
                cancellationToken).ConfigureAwait(false);

            var list = new List<Currency>();

            if (Fields.Get(document, "currencies_detailed") is List<object?> rows)
            {
                foreach (var row in rows)
                {
                    if (row is Dictionary<string, object?> entry)
                    {
                        list.Add(new Currency(entry));
                    }
                }
            }

            cached = list.AsReadOnly();
            return cached;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The entry for an exact code, when the catalogue has it.</summary>
    /// <param name="code">The NP code.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The entry, or null.</returns>
    public async Task<Currency?> FindAsync(string code, CancellationToken cancellationToken = default)
    {
        foreach (var currency in await ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(currency.Code, code, StringComparison.Ordinal))
            {
                return currency;
            }
        }

        return null;
    }

    /// <summary>Drops the cache, so the next call fetches again.</summary>
    public void Invalidate() => cached = null;

    /// <summary>Releases the cache gate.</summary>
    public void Dispose() => gate.Dispose();
}
