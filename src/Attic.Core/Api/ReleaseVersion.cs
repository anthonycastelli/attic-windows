namespace Attic.Core.Api;

/// <summary>A release version such as 0.2.5 or v1.0.0-beta.2, compared part by part. A
/// pre-release sorts before its release.</summary>
public sealed class ReleaseVersion : IComparable<ReleaseVersion>
{
    private readonly int[] numbers;
    private readonly string? preRelease;

    private ReleaseVersion(int[] numbers, string? preRelease) => (this.numbers, this.preRelease) = (numbers, preRelease);

    public static ReleaseVersion? Parse(string text)
    {
        text = text.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        text = text.Split('+')[0];
        var parts = text.Split('-', 2);
        if (parts.Length == 2 && parts[1].Length == 0) return null;
        var fields = parts[0].Split('.');
        if (fields.Length > 4) return null;
        var numbers = new int[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            if (!fields[i].All(char.IsAsciiDigit) || !int.TryParse(fields[i], out numbers[i])) return null;
        }
        return new ReleaseVersion(numbers, parts.Length == 2 ? parts[1] : null);
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        for (var i = 0; i < Math.Max(numbers.Length, other.numbers.Length); i++)
        {
            var order = numbers.ElementAtOrDefault(i).CompareTo(other.numbers.ElementAtOrDefault(i));
            if (order != 0) return order;
        }
        return (preRelease, other.preRelease) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            var (left, right) => ComparePreRelease(left, right),
        };
    }

    /// <summary>beta.10 comes after beta.2: number parts compare as numbers.</summary>
    private static int ComparePreRelease(string left, string right)
    {
        var (a, b) = (left.Split('.'), right.Split('.'));
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var order = int.TryParse(a[i], out var x) && int.TryParse(b[i], out var y)
                ? x.CompareTo(y)
                : string.CompareOrdinal(a[i], b[i]);
            if (order != 0) return order;
        }
        return a.Length.CompareTo(b.Length);
    }

    public override string ToString() => string.Join('.', numbers) + (preRelease is null ? "" : "-" + preRelease);

    /// <summary>False when either isn't a version, so a development build never asks to update.</summary>
    public static bool IsNewer(string latest, string current) =>
        Parse(latest) is { } a && Parse(current) is { } b && a.CompareTo(b) > 0;
}
