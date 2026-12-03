using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Payzum;

/// <summary>Invoices on the merchant surface.</summary>
public sealed class PaymentsResource
{
    private readonly PayzumClient client;

    internal PaymentsResource(PayzumClient client) => this.client = client;

    /// <summary>Create an invoice.</summary>
    /// <param name="parameters">The invoice to create.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The created invoice.</returns>
    /// <exception cref="PayzumValidationException">The input cannot work.</exception>
    /// <exception cref="PayzumApiException">The API rejected the request.</exception>
    public async Task<Payment> CreateAsync(CreatePaymentParams parameters, CancellationToken cancellationToken = default)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(parameters);
#else
        if (parameters is null)
        {
            throw new ArgumentNullException(nameof(parameters));
        }
#endif

        if (parameters.PricingMode is not ("fiat" or "direct"))
        {
            throw new PayzumValidationException("pricingMode", "must be \"fiat\" or \"direct\"");
        }

        // The API rejects this combination with INVALID_REQUEST; catching it here
        // saves a round trip and names the problem plainly.
        if (parameters.PricingMode == "direct" && parameters.PayCurrency == "all")
        {
            throw new PayzumValidationException(
                "payCurrency", "pricing_mode \"direct\" cannot be combined with pay_currency \"all\"");
        }

        if (string.IsNullOrEmpty(parameters.PriceAmount))
        {
            throw new PayzumValidationException("priceAmount", "is required");
        }

        if (!Json.IsPositiveDecimal(parameters.PriceAmount))
        {
            throw new PayzumValidationException("priceAmount", "must be a positive decimal string");
        }

        if (string.IsNullOrEmpty(parameters.PriceCurrency))
        {
            throw new PayzumValidationException("priceCurrency", "is required");
        }

        if (string.IsNullOrEmpty(parameters.PayCurrency))
        {
            throw new PayzumValidationException("payCurrency", "is required");
        }

        RequireHttps("ipnCallbackUrl", parameters.IpnCallbackUrl);
        RequireHttps("successUrl", parameters.SuccessUrl);
        RequireHttps("cancelUrl", parameters.CancelUrl);

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["price_amount"] = parameters.PriceAmount,
            ["price_currency"] = parameters.PriceCurrency,
            ["pay_currency"] = parameters.PayCurrency,
            ["pricing_mode"] = parameters.PricingMode,
        };

        AddIfPresent(payload, "order_id", parameters.OrderId);
        AddIfPresent(payload, "order_description", parameters.OrderDescription);
        AddIfPresent(payload, "network", parameters.Network);
        AddIfPresent(payload, "ipn_callback_url", parameters.IpnCallbackUrl?.ToString());
        AddIfPresent(payload, "success_url", parameters.SuccessUrl?.ToString());
        AddIfPresent(payload, "cancel_url", parameters.CancelUrl?.ToString());

        var created = await client
            .CreatePaymentAsync(payload, parameters.IdempotencyKey, cancellationToken)
            .ConfigureAwait(false);

        return new Payment(created);
    }

    /// <summary>
    /// Read one invoice by Payzum <c>payment_id</c> or by your own
    /// <c>order_id</c>.
    /// </summary>
    /// <param name="idOrOrderId">Either identifier.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The invoice.</returns>
    public async Task<Payment> GetAsync(string idOrOrderId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(idOrOrderId))
        {
            throw new PayzumValidationException("idOrOrderId", "is required");
        }

        var document = await client.SendAsync(
            new PayzumClient.RequestOptions
            {
                Method = "GET",
                Path = "/v1/payment/" + Uri.EscapeDataString(idOrOrderId),
            },
            cancellationToken).ConfigureAwait(false);

        return new Payment(document);
    }

    /// <summary>List invoices, newest first by default.</summary>
    /// <remarks>
    /// The arguments are validated strictly, because the server silently falls
    /// back to <c>created_at</c> for an unrecognised <c>sortBy</c> — which turns a
    /// typo into quietly wrong ordering.
    /// </remarks>
    /// <param name="limit">Page size, 1–100.</param>
    /// <param name="page">Zero-based page index.</param>
    /// <param name="sortBy"><c>created_at</c> or <c>updated_at</c>.</param>
    /// <param name="orderBy"><c>asc</c> or <c>desc</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One page of invoices.</returns>
    public async Task<PaymentPage> ListAsync(
        int limit = 10,
        int page = 0,
        string sortBy = "created_at",
        string orderBy = "desc",
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 100)
        {
            throw new PayzumValidationException("limit", "must be between 1 and 100");
        }

        if (page < 0)
        {
            throw new PayzumValidationException("page", "is zero-based and cannot be negative");
        }

        if (sortBy is not ("created_at" or "updated_at"))
        {
            throw new PayzumValidationException("sortBy", "must be \"created_at\" or \"updated_at\"");
        }

        if (orderBy is not ("asc" or "desc"))
        {
            throw new PayzumValidationException("orderBy", "must be \"asc\" or \"desc\"");
        }

        var document = await client.SendAsync(
            new PayzumClient.RequestOptions
            {
                Method = "GET",
                Path = "/v1/payment",
                Query = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["sortBy"] = sortBy,
                    ["orderBy"] = orderBy,
                },
            },
            cancellationToken).ConfigureAwait(false);

        return new PaymentPage(document);
    }

    private static void AddIfPresent(Dictionary<string, object?> payload, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            payload[key] = value;
        }
    }

    private static void RequireHttps(string field, Uri? value)
    {
        if (value is null)
        {
            return;
        }

        if (!value.IsAbsoluteUri || value.Scheme != Uri.UriSchemeHttps)
        {
            throw new PayzumValidationException(field, "must be an absolute https URL");
        }
    }
}
