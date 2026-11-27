using System.Text.RegularExpressions;

namespace DotHarness.Acp.Registry;

internal static partial class RegistryVersions
{
    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+", RegexOptions.CultureInvariant)]
    internal static partial Regex IndexPattern();

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant)]
    internal static partial Regex StablePattern();

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+(-preview\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    internal static partial Regex PreviewPattern();

    internal static int Compare(string left, string right)
    {
        var a = left.Split('.');
        var b = right.Split('.');
        for (var i = 0; i < 3; i++)
        {
            var comparison = CompareNumber(i == 2 ? Patch(a[i]) : a[i], i == 2 ? Patch(b[i]) : b[i]);
            if (comparison != 0)
                return comparison;
        }

        return (a.Length, b.Length) switch
        {
            (3, 3) => 0,
            (3, _) => 1,
            (_, 3) => -1,
            _ => CompareNumber(a[3], b[3])
        };
    }

    private static ReadOnlySpan<char> Patch(string value)
    {
        var suffix = value.IndexOf('-');
        return suffix < 0 ? value.AsSpan() : value.AsSpan(0, suffix);
    }

    private static int CompareNumber(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        a = a.TrimStart('0');
        b = b.TrimStart('0');
        return a.Length == b.Length ? a.SequenceCompareTo(b) : a.Length.CompareTo(b.Length);
    }
}
