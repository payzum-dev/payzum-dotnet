using System;
using System.Collections.Generic;

namespace Payzum;

/// <summary>
/// Dictionary reads that work on every target framework.
/// </summary>
/// <remarks>
/// <c>GetValueOrDefault</c> is an extension that only exists from .NET Core
/// onwards; netstandard2.0 consumers would not have it, so the read lives here.
/// </remarks>
internal static class Fields
{
    /// <summary>Read a field, or null when it is absent.</summary>
    /// <param name="document">The decoded object.</param>
    /// <param name="key">The field name.</param>
    /// <returns>The value, or null.</returns>
    public static object? Get(IReadOnlyDictionary<string, object?> document, string key) =>
        document is not null && document.TryGetValue(key, out var value) ? value : null;
}
