using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Payzum;
using Xunit;

namespace Payzum.Tests;

/// <summary>
/// Money must never pass through a floating type, in either direction.
/// </summary>
public sealed class JsonTests
{
    [Fact]
    public void DecodeKeepsEveryDigit()
    {
        var decoded = Json.Decode("{\"pay_amount\":0.123456789012345678,\"actually_paid\":12345678901234567890}");

        Assert.Equal("0.123456789012345678", decoded["pay_amount"]);
        Assert.Equal("12345678901234567890", decoded["actually_paid"]);
    }

    [Fact]
    public void DecodeLeavesDigitsInsideStringsAlone()
    {
        var decoded = Json.Decode("{\"order_id\":\"ORDER-12345\",\"desc\":\"say \\\"42\\\" now\",\"amount\":1.5}");

        Assert.Equal("ORDER-12345", decoded["order_id"]);
        Assert.Equal("say \"42\" now", decoded["desc"]);
        Assert.Equal("1.5", decoded["amount"]);
    }

    [Fact]
    public void DecodeKeepsNestedNumbersExact()
    {
        var decoded = Json.Decode("{\"data\":[{\"amount\":0.1}],\"meta\":{\"total\":3}}");

        var rows = Assert.IsType<List<object?>>(decoded["data"]);
        var first = Assert.IsType<Dictionary<string, object?>>(rows[0]);
        Assert.Equal("0.1", first["amount"]);

        var meta = Assert.IsType<Dictionary<string, object?>>(decoded["meta"]);
        Assert.Equal("3", meta["total"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    public void DecodeRejectsMalformedInput(string input)
    {
        Assert.Throws<PayzumValidationException>(() => Json.Decode(input));
    }

    [Fact]
    public void EncodeEmitsTheNamedFieldAsAnExactNumberOnly()
    {
        var body = Json.EncodeExact(
            new Dictionary<string, object?>
            {
                ["price_amount"] = "0.123456789012345678",
                ["order_id"] = "ORDER-49.99",
            },
            new[] { "price_amount" });

        Assert.Contains("\"price_amount\":0.123456789012345678", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"price_amount\":\"", body, StringComparison.Ordinal);
        Assert.Contains("\"order_id\":\"ORDER-49.99\"", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1,\"admin\":true")]
    [InlineData("1 ")]
    [InlineData("1_000")]
    [InlineData("0x1p-2")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("+1")]
    [InlineData("")]
    public void EncodeRejectsAnythingThatIsNotAPlainDecimal(string amount)
    {
        Assert.Throws<PayzumValidationException>(() =>
            Json.EncodeExact(new Dictionary<string, object?> { ["price_amount"] = amount }, new[] { "price_amount" }));
    }

    [Fact]
    public void EncodeRefusesAContainerBecauseUnquotingWouldBeAmbiguous()
    {
        Assert.Throws<PayzumValidationException>(() =>
            Json.EncodeExact(
                new Dictionary<string, object?> { ["metadata"] = new Dictionary<string, object?>() },
                Array.Empty<string>()));
    }

    [Fact]
    public void EncodeAcceptsIntegersAndEscapesStrings()
    {
        var body = Json.EncodeExact(
            new Dictionary<string, object?>
            {
                ["price_amount"] = "49.99",
                ["note"] = "line\nbreak \"quoted\"",
            },
            new[] { "price_amount" });

        Assert.Contains("\"price_amount\":49.99", body, StringComparison.Ordinal);
        Assert.Contains("line\\nbreak \\\"quoted\\\"", body, StringComparison.Ordinal);

        // Whatever it produced must be valid JSON.
        using var document = JsonDocument.Parse(body);
        Assert.Equal(JsonValueKind.Number, document.RootElement.GetProperty("price_amount").ValueKind);
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("0.0", false)]
    [InlineData("0e10", false)]
    [InlineData("-1", false)]
    [InlineData("49.99", true)]
    [InlineData("0.000001", true)]
    public void PositiveDecimalDecidesOnTheMantissa(string value, bool expected) =>
        Assert.Equal(expected, Json.IsPositiveDecimal(value));
}
