using System;
using System.Collections.Generic;

namespace Payzum;

/// <summary>
/// One canonical payment status, mapped from the two vocabularies the API uses.
/// </summary>
/// <remarks>
/// The merchant surface emits five values and the buyer surface emits six, with
/// no name in common. Without one mapping every integrator invents their own,
/// and the interesting cases are exactly where they get it wrong.
/// </remarks>
public enum PaymentStatus
{
    /// <summary>The invoice exists and nothing has arrived yet.</summary>
    Waiting,

    /// <summary>Some of the amount arrived. Not paid in full.</summary>
    PartiallyPaid,

    /// <summary>Paid in full. The only state safe to fulfil.</summary>
    Finished,

    /// <summary>The invoice expired before it was paid.</summary>
    Expired,

    /// <summary>The payment failed.</summary>
    Failed,
}

/// <summary>
/// Maps the wire vocabularies onto <see cref="PaymentStatus"/>.
/// </summary>
public static class PaymentStatuses
{
    /// <summary>The five canonical wire values, in documentation order.</summary>
    public static IReadOnlyList<PaymentStatus> All { get; } = new[]
    {
        PaymentStatus.Waiting,
        PaymentStatus.PartiallyPaid,
        PaymentStatus.Finished,
        PaymentStatus.Expired,
        PaymentStatus.Failed,
    };

    /// <summary>
    /// Map <c>payment_status</c> from the merchant surface.
    /// </summary>
    /// <remarks>
    /// Only these five ever appear. <c>unconfirmed</c> does not exist — older
    /// docs listed it. <c>overpaid</c> arrives as <see cref="PaymentStatus.Finished"/>
    /// and <c>cancelled</c> as <see cref="PaymentStatus.Failed"/>.
    /// </remarks>
    /// <param name="value">The wire value.</param>
    /// <returns>The canonical status.</returns>
    /// <exception cref="PayzumUnknownStatusException">The value is not one of the five.</exception>
    public static PaymentStatus FromMerchant(string value) => value switch
    {
        "waiting" => PaymentStatus.Waiting,
        "partially_paid" => PaymentStatus.PartiallyPaid,
        "finished" => PaymentStatus.Finished,
        "expired" => PaymentStatus.Expired,
        "failed" => PaymentStatus.Failed,
        _ => throw new PayzumUnknownStatusException("merchant", value),
    };

    /// <summary>
    /// Map <c>status</c> from the buyer surface
    /// (<c>GET /v1/invoices/{id}/status</c>).
    /// </summary>
    /// <remarks>
    /// <c>overpaid</c> collapses to <see cref="PaymentStatus.Finished"/> and
    /// <c>cancelled</c> to <see cref="PaymentStatus.Failed"/>, so both surfaces
    /// produce the same canonical value for the same invoice.
    /// </remarks>
    /// <param name="value">The wire value.</param>
    /// <returns>The canonical status.</returns>
    /// <exception cref="PayzumUnknownStatusException">The value is not one of the six.</exception>
    public static PaymentStatus FromBuyer(string value) => value switch
    {
        "pending" => PaymentStatus.Waiting,
        "partial" => PaymentStatus.PartiallyPaid,
        "paid" or "overpaid" => PaymentStatus.Finished,
        "expired" => PaymentStatus.Expired,
        "cancelled" => PaymentStatus.Failed,
        _ => throw new PayzumUnknownStatusException("buyer", value),
    };

    /// <summary>The wire value for the merchant surface.</summary>
    /// <param name="status">The canonical status.</param>
    /// <returns>The value the API uses.</returns>
    public static string ToWire(PaymentStatus status) => status switch
    {
        PaymentStatus.Waiting => "waiting",
        PaymentStatus.PartiallyPaid => "partially_paid",
        PaymentStatus.Finished => "finished",
        PaymentStatus.Expired => "expired",
        PaymentStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    /// <summary>No further transitions happen from here.</summary>
    /// <param name="status">The canonical status.</param>
    /// <returns><see langword="true"/> for finished, expired and failed.</returns>
    public static bool IsTerminal(PaymentStatus status) =>
        status is PaymentStatus.Finished or PaymentStatus.Expired or PaymentStatus.Failed;

    /// <summary>The invoice was paid in full and is safe to fulfil.</summary>
    /// <param name="status">The canonical status.</param>
    /// <returns><see langword="true"/> only for finished.</returns>
    public static bool IsPaid(PaymentStatus status) => status == PaymentStatus.Finished;
}
