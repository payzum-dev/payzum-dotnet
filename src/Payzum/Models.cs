using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Payzum;

/// <summary>
/// An invoice on the merchant surface.
/// </summary>
/// <remarks>
/// Monetary fields are decimal <b>strings</b>, exactly as the server sent them.
/// <see cref="Raw"/> keeps every field the API returned, so a new one never
/// breaks a caller.
/// </remarks>
public sealed class Payment
{
    /// <summary>Wraps a decoded response.</summary>
    /// <param name="raw">The decoded document.</param>
    internal Payment(Dictionary<string, object?> raw)
    {
        Raw = raw;
        PaymentId = PayzumClient.ToStringOrNull(Fields.Get(raw, "payment_id"));
        WireStatus = PayzumClient.ToStringOrNull(Fields.Get(raw, "payment_status"));
        PayAddress = PayzumClient.ToStringOrNull(Fields.Get(raw, "pay_address"));
        PriceAmount = PayzumClient.ToStringOrNull(Fields.Get(raw, "price_amount"));
        PriceCurrency = PayzumClient.ToStringOrNull(Fields.Get(raw, "price_currency"));
        PayAmount = PayzumClient.ToStringOrNull(Fields.Get(raw, "pay_amount"));
        PayCurrency = PayzumClient.ToStringOrNull(Fields.Get(raw, "pay_currency"));
        ActuallyPaid = PayzumClient.ToStringOrNull(Fields.Get(raw, "actually_paid"));
        AmountReceived = PayzumClient.ToStringOrNull(Fields.Get(raw, "amount_received"));
        OrderId = PayzumClient.ToStringOrNull(Fields.Get(raw, "order_id"));
        InvoiceUrl = PayzumClient.ToStringOrNull(Fields.Get(raw, "invoice_url"));
        Network = PayzumClient.ToStringOrNull(Fields.Get(raw, "network"));
    }

    /// <summary>The Payzum payment id. Final once created.</summary>
    public string? PaymentId { get; }

    /// <summary>The raw <c>payment_status</c> the API sent.</summary>
    public string? WireStatus { get; }

    /// <summary>The single-use deposit address, or null on an unresolved draft.</summary>
    public string? PayAddress { get; }

    /// <summary>The price, as an exact decimal string.</summary>
    public string? PriceAmount { get; }

    /// <summary>The price currency.</summary>
    public string? PriceCurrency { get; }

    /// <summary>The amount to pay, or null on an unresolved draft.</summary>
    public string? PayAmount { get; }

    /// <summary>The asset to pay, or null on an unresolved draft.</summary>
    public string? PayCurrency { get; }

    /// <summary>What has actually arrived, as an exact decimal string.</summary>
    public string? ActuallyPaid { get; }

    /// <summary>Alias of <see cref="ActuallyPaid"/>.</summary>
    public string? AmountReceived { get; }

    /// <summary>Your own reference, echoed verbatim.</summary>
    public string? OrderId { get; }

    /// <summary>The hosted checkout URL, or null when none is configured.</summary>
    public string? InvoiceUrl { get; }

    /// <summary>The chain, when the invoice resolved to one.</summary>
    public string? Network { get; }

    /// <summary>Every field the API returned.</summary>
    public IReadOnlyDictionary<string, object?> Raw { get; }

    /// <summary>
    /// The canonical status, or null when the API sent a value this version does
    /// not know.
    /// </summary>
    /// <remarks>
    /// A value this SDK does not recognise is not guessed at: treating a new
    /// status as paid would fulfil an unpaid order.
    /// </remarks>
    public PaymentStatus? Status =>
        WireStatus is null ? null : TryParse(WireStatus);

    private static PaymentStatus? TryParse(string value)
    {
        try
        {
            return PaymentStatuses.FromMerchant(value);
        }
        catch (PayzumUnknownStatusException)
        {
            return null;
        }
    }
}

/// <summary>One page of invoices.</summary>
/// <remarks>
/// Pagination is <c>page</c> (zero-based) plus <c>limit</c>, not an offset.
/// Drafts created with <c>pay_currency: "all"</c> that nobody resolved are not
/// listed; fetch those by id.
/// </remarks>
public sealed class PaymentPage
{
    /// <summary>Wraps a decoded page.</summary>
    /// <param name="raw">The decoded document.</param>
    internal PaymentPage(Dictionary<string, object?> raw)
    {
        var items = new List<Payment>();

        if (Fields.Get(raw, "data") is List<object?> rows)
        {
            foreach (var row in rows)
            {
                if (row is Dictionary<string, object?> entry)
                {
                    items.Add(new Payment(entry));
                }
            }
        }

        Items = items;
        Limit = PayzumClient.ToInt(Fields.Get(raw, "limit"));
        Page = PayzumClient.ToInt(Fields.Get(raw, "page"));
        PagesCount = PayzumClient.ToInt(Fields.Get(raw, "pagesCount"));
        Total = PayzumClient.ToInt(Fields.Get(raw, "total"));
    }

    /// <summary>The invoices on this page.</summary>
    public IReadOnlyList<Payment> Items { get; }

    /// <summary>The page size that was applied.</summary>
    public int Limit { get; }

    /// <summary>The zero-based page index.</summary>
    public int Page { get; }

    /// <summary>How many pages exist in total.</summary>
    public int PagesCount { get; }

    /// <summary>How many invoices exist in total.</summary>
    public int Total { get; }
}

/// <summary>The input to <see cref="PaymentsResource.CreateAsync"/>.</summary>
public sealed class CreatePaymentParams
{
    /// <summary>The price, as a decimal string: nothing is rounded on the way in.</summary>
    public string PriceAmount { get; set; } = string.Empty;

    /// <summary>The price currency, for example <c>usd</c>.</summary>
    public string PriceCurrency { get; set; } = string.Empty;

    /// <summary>
    /// An NP code (<c>usdttrc20</c>), a bare symbol combined with
    /// <see cref="Network"/>, or <c>all</c> to let the buyer pick.
    /// </summary>
    public string PayCurrency { get; set; } = string.Empty;

    /// <summary><c>fiat</c> (default) or <c>direct</c>.</summary>
    public string PricingMode { get; set; } = "fiat";

    /// <summary>Your reference, echoed back in the invoice and the notification.</summary>
    public string? OrderId { get; set; }

    /// <summary>Shown on the hosted checkout.</summary>
    public string? OrderDescription { get; set; }

    /// <summary>The chain, when <see cref="PayCurrency"/> is a bare symbol.</summary>
    public string? Network { get; set; }

    /// <summary>Where this invoice's notifications go. Overrides the dashboard webhook.</summary>
    public Uri? IpnCallbackUrl { get; set; }

    /// <summary>Where the buyer lands after paying.</summary>
    public Uri? SuccessUrl { get; set; }

    /// <summary>Where the buyer lands on cancel.</summary>
    public Uri? CancelUrl { get; set; }

    /// <summary>Supplying one makes a retry safe. Without one, a create is never retried.</summary>
    public string? IdempotencyKey { get; set; }
}
