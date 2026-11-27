using System.Globalization;
using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>Display helpers for scorecards and metrics. An unknown value is always "-".</summary>
public static class MetricsFormat
{
    public const string Unknown = "-";

    public static string Number(long? value) => value is { } v ? v.ToString("N0", CultureInfo.InvariantCulture).Replace(',', ' ') : Unknown;

    public static string Cost(decimal? value) => value is { } v ? "$" + v.ToString("0.00", CultureInfo.InvariantCulture) : Unknown;

    public static string Ratio(double? value) => value is { } v ? v.ToString("P0", CultureInfo.InvariantCulture) : Unknown;

    public static string Decimal(double? value) => value is { } v ? v.ToString("0.0#", CultureInfo.InvariantCulture) : Unknown;

    public static string Money(double? value) => value is { } v ? "$" + v.ToString("0.00", CultureInfo.InvariantCulture) : Unknown;

    public static string Seconds(double? value)
    {
        if (value is not { } v) return Unknown;
        var t = TimeSpan.FromSeconds(v);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{t.Seconds}s";
    }

    /// <summary>"based on N runs" plus, when some were left out, "M left out (unknown)".</summary>
    public static string Basis(FigureDto f) =>
        f.LeftOut > 0 ? $"based on {f.BasedOn}, {f.LeftOut} left out (unknown)" : $"based on {f.BasedOn}";
}
