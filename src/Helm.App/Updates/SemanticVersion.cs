using System.Globalization;

namespace Helm.App.Updates;

/// <summary>
/// Semantic version (SemVer 2.0) parser and comparator used for GitHub Releases tags (<c>v0.2.0</c>,
/// <c>0.2.0-beta.1</c>, <c>1.0.0+abc123</c>). Build metadata after <c>+</c> is ignored when comparing.
/// </summary>
public readonly record struct SemanticVersion(int Major, int Minor, int Patch, string? Prerelease = null)
    : IComparable<SemanticVersion>
{
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        // Strip build metadata (+...).
        var plus = span.IndexOf('+');
        if (plus >= 0)
        {
            span = span[..plus];
        }

        string? prerelease = null;
        var dash = span.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = span[(dash + 1)..].ToString();
            if (prerelease.Length == 0)
            {
                return false;
            }

            span = span[..dash];
        }

        var firstDot = span.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }

        var rest = span[(firstDot + 1)..];
        var secondDot = rest.IndexOf('.');
        ReadOnlySpan<char> majorSpan = span[..firstDot];
        ReadOnlySpan<char> minorSpan;
        ReadOnlySpan<char> patchSpan;

        if (secondDot < 0)
        {
            minorSpan = rest;
            patchSpan = "0";
        }
        else
        {
            minorSpan = rest[..secondDot];
            var afterSecond = rest[(secondDot + 1)..];
            // Accept 4-part assembly versions like 1.0.0.0 by ignoring a trailing .0 revision.
            var thirdDot = afterSecond.IndexOf('.');
            patchSpan = thirdDot >= 0 ? afterSecond[..thirdDot] : afterSecond;
        }

        if (!int.TryParse(majorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(minorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(patchSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        version = new SemanticVersion(major, minor, patch, prerelease);
        return true;
    }

    public int CompareTo(SemanticVersion other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0)
        {
            return cmp;
        }

        // SemVer 2.0 §11: a normal version has higher precedence than a pre-release version.
        if (!IsPrerelease && !other.IsPrerelease)
        {
            return 0;
        }

        if (!IsPrerelease)
        {
            return 1;
        }

        if (!other.IsPrerelease)
        {
            return -1;
        }

        var aParts = Prerelease!.Split('.');
        var bParts = other.Prerelease!.Split('.');
        var len = Math.Min(aParts.Length, bParts.Length);
        for (var i = 0; i < len; i++)
        {
            var aNum = int.TryParse(aParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var ai);
            var bNum = int.TryParse(bParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bi);
            if (aNum && bNum)
            {
                cmp = ai.CompareTo(bi);
            }
            else if (aNum != bNum)
            {
                // Numeric identifiers always have lower precedence than non-numeric identifiers.
                cmp = aNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(aParts[i], bParts[i]);
            }

            if (cmp != 0)
            {
                return cmp;
            }
        }

        return aParts.Length.CompareTo(bParts.Length);
    }

    public static bool operator >(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) > 0;
    public static bool operator <(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) < 0;
    public static bool operator >=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) >= 0;
    public static bool operator <=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) <= 0;

    public override string ToString() => IsPrerelease
        ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-{Prerelease}")
        : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
}
