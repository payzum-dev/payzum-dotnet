using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Payzum;

/// <summary>The public estimate and minimum-amount endpoints.</summary>
public sealed class RatesResource
{
    private readonly PayzumClient client;

    internal RatesResource(PayzumClient client) => this.client = client;

    /// <summary>Convert an amount between two currencies.</summary>
    /// <param name="amount">The amount, as a decimal string.</param>
    /// <param name="currencyFrom">The source currency.</param>
    /// <param name="currencyTo">The target asset.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The estimate, including <c>min_amount_usd</c> and <c>below_minimum</c>.</returns>
    public async Task<Dictionary<string, object?>> EstimateAsync(
        string amount,
        string currencyFrom,
        string currencyTo,
        CancellationToken cancellationToken = default)
    {
        if (!Json.IsPositiveDecimal(amount))
        {
            throw new PayzumValidationException("amount", "must be a positive decimal string");
        }

        RequireCurrencies(currencyFrom, currencyTo);

        return await client.SendAsync(
            new PayzumClient.RequestOptions
            {
                Method = "GET",
                Path = "/v1/estimate",
                Authenticated = false,
                Query = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["amount"] = amount,
                    ["currency_from"] = currencyFrom,
                    ["currency_to"] = currencyTo,
                },
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read the minimum amount for a currency pair.</summary>
    /// <remarks>
    /// The endpoint ignores the network — <c>eth</c> reports the mainnet minimum
    /// even when the cheapest chain is 20x lower — so treat it as a floor.
    /// </remarks>
    /// <param name="currencyFrom">The source currency.</param>
    /// <param name="currencyTo">The target asset.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The minimum, in both the asset and USD.</returns>
    public Task<Dictionary<string, object?>> MinAmountAsync(
        string currencyFrom,
        string currencyTo,
        CancellationToken cancellationToken = default)
    {
        RequireCurrencies(currencyFrom, currencyTo);

        return client.SendAsync(
            new PayzumClient.RequestOptions
            {
                Method = "GET",
                Path = "/v1/min-amount",
                Authenticated = false,
                Query = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["currency_from"] = currencyFrom,
                    ["currency_to"] = currencyTo,
                },
            },
            cancellationToken);
    }

    private static void RequireCurrencies(string currencyFrom, string currencyTo)
    {
        if (string.IsNullOrEmpty(currencyFrom) || string.IsNullOrEmpty(currencyTo))
        {
            throw new PayzumValidationException("currency", "from and to are required");
        }
    }
}
