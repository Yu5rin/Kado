using System.Globalization;

namespace Kado.Presentation.Update;

/// <summary>
/// 版（1.2.3）。タグの v の有無と前後の空白は無視し、数値で比べる（1.10.0 &gt; 1.9.0）。
/// 「-beta」などの付いた版は、正式版と混ぜないよう読まない。
/// </summary>
public readonly record struct UpdateVersion(int Major, int Minor, int Patch) : IComparable<UpdateVersion>
{
    public static bool TryParse(string? text, out UpdateVersion version)
    {
        version = default;
        var s = text?.Trim() ?? string.Empty;
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];

        // 4つ目（ビルド番号）は比べない。アセンブリの版は4桁で来る
        var parts = s.Split('.');
        if (parts.Length is < 2 or > 4) return false;

        var numbers = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        }

        version = new UpdateVersion(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public int CompareTo(UpdateVersion other) =>
        (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));

    public static bool operator >(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) > 0;

    public static bool operator <(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) < 0;

    public static bool operator >=(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) >= 0;

    public static bool operator <=(UpdateVersion a, UpdateVersion b) => a.CompareTo(b) <= 0;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}
