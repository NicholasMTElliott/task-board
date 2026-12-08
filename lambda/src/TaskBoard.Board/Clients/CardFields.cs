using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// The three card attributes that are columns on <c>board_card</c> (V36) instead of free-form <c>fields</c>:
/// type, priority, estimate. Names are matched case-insensitively. Parsers throw <see cref="ArgumentException"/>
/// with a plain message.
/// </summary>
public static class CardFields
{
    public const string Type = "type";
    public const string Priority = "priority";
    public const string Estimate = "estimate";

    /// <summary>Largest estimate the column holds (NUMERIC(8,2)).</summary>
    public const decimal MaxEstimate = 999999.99m;

    private static readonly Regex TypeRegex = new("^[a-z][a-z0-9_-]{0,31}$", RegexOptions.Compiled);
    private static readonly Regex PriorityRegex = new("^P[0-9]$", RegexOptions.Compiled);

    /// <summary>True for <c>type</c>, <c>priority</c>, <c>estimate</c> in any case.</summary>
    public static bool IsTyped(string? name) =>
        name is not null &&
        (name.Equals(Type, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(Priority, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(Estimate, StringComparison.OrdinalIgnoreCase));

    /// <summary>Lower-cased type key, <c>^[a-z][a-z0-9_-]{0,31}$</c>.</summary>
    public static string ParseType(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        if (!TypeRegex.IsMatch(v))
            throw new ArgumentException($"Card type '{value}' is not valid. Use a lower-case key such as 'story' or 'task' (letters, digits, '_' or '-', up to 32 characters).");
        return v;
    }

    /// <summary>Upper-cased <c>P0</c>..<c>P9</c>.</summary>
    public static string ParsePriority(string? value)
    {
        var v = (value ?? "").Trim().ToUpperInvariant();
        if (!PriorityRegex.IsMatch(v))
            throw new ArgumentException($"Priority '{value}' is not valid. Use P0 to P9.");
        return v;
    }

    /// <summary>Invariant-culture decimal, 0 to <see cref="MaxEstimate"/>, rounded to 2 places.</summary>
    public static decimal ParseEstimate(string? value)
    {
        if (!decimal.TryParse((value ?? "").Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d) || d < 0)
            throw new ArgumentException($"Estimate '{value}' is not valid. Use a number of 0 or more, such as 3 or 2.5.");
        d = Math.Round(d, 2, MidpointRounding.AwayFromZero);
        if (d > MaxEstimate)
            throw new ArgumentException($"Estimate '{value}' is too large. The most it can be is {MaxEstimate.ToString(CultureInfo.InvariantCulture)}.");
        return d;
    }

    /// <summary>Estimate as text without trailing zeros (<c>3</c>, <c>2.5</c>).</summary>
    public static string FormatEstimate(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
