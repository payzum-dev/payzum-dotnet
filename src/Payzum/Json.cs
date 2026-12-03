using System;
using System.Text.RegularExpressions;

namespace Payzum;

/// <summary>
/// JSON that does not silently round money.
/// </summary>
/// <remarks>
/// <para>
/// The payments surface returns monetary fields as JSON numbers, frozen for
/// NowPayments compatibility. Deserialising those into <see cref="double"/> — or
/// even into <see cref="decimal"/> via a converter — invites a silent change:
/// <c>0.123456789012345678</c> stops being what the server sent.
/// </para>
/// <para>
/// So decoding keeps every number as its exact source text, taken from
/// <see cref="System.Text.Json.JsonElement.GetRawText"/>, which returns the
/// literal slice the server sent rather than a re-formatted value.
/// </para>
/// <para>
/// Encoding goes through <see cref="EncodeExact"/>, which validates the literal
/// against <see cref="IsDecimal"/> before writing it unquoted. That is the only
/// place a value can leave this SDK as a number, and it is a strict allowlist:
/// no exponent-only strings, no leading zeros, no underscores, no <c>NaN</c>.
/// </para>
/// </remarks>
public static class Json
{
    private static readonly char[] ExponentMarkers = { 'e', 'E' };

    private static readonly Regex DecimalLiteral = new(
        @"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Whether a string is a plain JSON number literal.
    /// </summary>
    /// <remarks>
    /// Deliberately stricter than <see cref="decimal.TryParse(string, out decimal)"/>,
    /// which accepts thousands separators, a leading <c>+</c>, whitespace and
    /// <c>NaN</c> depending on the culture.
    /// </remarks>
    /// <param name="value">The candidate.</param>
    /// <returns><see langword="true"/> when it can be emitted as a JSON number.</returns>
    public static bool IsDecimal(string? value) => value is not null && DecimalLiteral.IsMatch(value);

    /// <summary>
    /// Whether a string is a decimal literal greater than zero.
    /// </summary>
    /// <remarks>
    /// Decided on the mantissa, so <c>0e10</c> is not mistaken for a positive
    /// amount and its exponent digit is not counted as significant.
    /// </remarks>
    /// <param name="value">The candidate.</param>
    /// <returns><see langword="true"/> when the value is greater than zero.</returns>
    public static bool IsPositiveDecimal(string? value)
    {
        if (!IsDecimal(value) || value![0] == '-')
        {
            return false;
        }

        var exponent = value.IndexOfAny(ExponentMarkers);
        var mantissa = exponent >= 0 ? value.Substring(0, exponent) : value;

        foreach (var character in mantissa)
        {
            if (character is >= '1' and <= '9')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Decode a JSON object, keeping every number as its exact source text.
    /// </summary>
    /// <param name="json">The bytes or text from the server.</param>
    /// <returns>The top-level object, with numbers as <see cref="string"/>.</returns>
    /// <exception cref="PayzumValidationException">The payload is not a JSON object.</exception>
    public static System.Collections.Generic.Dictionary<string, object?> Decode(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);

            // Valid JSON that is not an object — an array, a bare string, null —
            // is still not a response this SDK can use, and it must not surface
            // as a framework exception.
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                throw new PayzumValidationException(
                    "response",
                    $"malformed JSON in API response: expected an object, got {document.RootElement.ValueKind}");
            }

            return DecodeElement(document.RootElement);
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new PayzumValidationException("response", $"malformed JSON in API response: {exception.Message}");
        }
    }

    /// <summary>
    /// Encode a flat payload, emitting the named fields as JSON numbers with
    /// every supplied digit.
    /// </summary>
    /// <remarks>
    /// The API types <c>price_amount</c> as a number, so it cannot be sent as a
    /// string — but casting <c>"0.123456789012345678"</c> to a floating type to
    /// satisfy that produces <c>0.12345678901234568</c> on the wire.
    /// </remarks>
    /// <param name="payload">Flat key/value pairs. Strings, numbers, bools and nulls only.</param>
    /// <param name="numericFields">Keys whose string values must land unquoted.</param>
    /// <returns>The request body.</returns>
    /// <exception cref="PayzumValidationException">A value cannot be emitted safely.</exception>
    public static string EncodeExact(
        System.Collections.Generic.IReadOnlyDictionary<string, object?> payload,
        System.Collections.Generic.IEnumerable<string> numericFields)
    {
        var numeric = new System.Collections.Generic.HashSet<string>(
            numericFields ?? Array.Empty<string>(), StringComparer.Ordinal);

        var builder = new System.Text.StringBuilder(128);
        builder.Append('{');

        var first = true;

        foreach (var pair in payload)
        {
            if (pair.Value is System.Collections.IDictionary or System.Collections.IList)
            {
                // A nested object would make "unquote exactly this field"
                // ambiguous, and the API's create body is flat.
                throw new PayzumValidationException("payload", $"field \"{pair.Key}\" is a container");
            }

            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            AppendString(builder, pair.Key);
            builder.Append(':');

            switch (pair.Value)
            {
                case null:
                    builder.Append("null");
                    break;
                case bool boolean:
                    builder.Append(boolean ? "true" : "false");
                    break;
                case string text when numeric.Contains(pair.Key):
                    if (!IsDecimal(text))
                    {
                        throw new PayzumValidationException(pair.Key, $"\"{text}\" is not a plain decimal number");
                    }

                    builder.Append(text);
                    break;
                case string text:
                    AppendString(builder, text);
                    break;
                case int or long or decimal:
                    if (numeric.Contains(pair.Key))
                    {
                        builder.Append(
                            Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        AppendString(
                            builder,
                            Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture)!);
                    }

                    break;
                default:
                    throw new PayzumValidationException(
                        "payload", $"field \"{pair.Key}\" is a {pair.Value.GetType().Name}, which cannot be encoded safely");
            }
        }

        builder.Append('}');
        return builder.ToString();
    }

    private static System.Collections.Generic.Dictionary<string, object?> DecodeElement(System.Text.Json.JsonElement element)
    {
        var result = new System.Collections.Generic.Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var property in element.EnumerateObject())
        {
            result[property.Name] = DecodeValue(property.Value);
        }

        return result;
    }

    private static object? DecodeValue(System.Text.Json.JsonElement element) => element.ValueKind switch
    {
        // The literal text the server sent, never a reformatted number.
        System.Text.Json.JsonValueKind.Number => element.GetRawText(),
        System.Text.Json.JsonValueKind.String => element.GetString(),
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Null => null,
        System.Text.Json.JsonValueKind.Object => DecodeElement(element),
        System.Text.Json.JsonValueKind.Array => DecodeArray(element),
        System.Text.Json.JsonValueKind.Undefined => null,
        _ => null,
    };

    private static System.Collections.Generic.List<object?> DecodeArray(System.Text.Json.JsonElement element) =>
        System.Linq.Enumerable.ToList(
            System.Linq.Enumerable.Select(element.EnumerateArray(), DecodeValue));

    /// <summary>
    /// A JSON string literal, escaped per RFC 8259.
    /// </summary>
    /// <remarks>
    /// Written here rather than borrowed so the escaping has the same behaviour on
    /// every target framework, and so a future serializer change cannot quietly
    /// alter what goes on the wire.
    /// </remarks>
    private static void AppendString(System.Text.StringBuilder builder, string value)
    {
        builder.Append('"');

        foreach (var character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (character < ' ')
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
    }
}
