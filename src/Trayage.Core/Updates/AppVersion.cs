using System.Runtime.InteropServices;

namespace Trayage.Core.Updates;

/// <summary>Parsed semantic version (major.minor.patch with an optional prerelease label).</summary>
public readonly record struct SemanticVersion(int Major, int Minor, int Patch, string? Prerelease)
    : IComparable<SemanticVersion>
{
    public int CompareTo(SemanticVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0)
        {
            return major;
        }

        var minor = Minor.CompareTo(other.Minor);
        if (minor != 0)
        {
            return minor;
        }

        var patch = Patch.CompareTo(other.Patch);
        if (patch != 0)
        {
            return patch;
        }

        // Per SemVer 2.0, a normal version has higher precedence than a prerelease version.
        if (Prerelease is null && other.Prerelease is null)
        {
            return 0;
        }

        if (Prerelease is null)
        {
            return 1;
        }

        if (other.Prerelease is null)
        {
            return -1;
        }

        return ComparePrerelease(Prerelease, other.Prerelease);
    }

    public override string ToString() =>
        Prerelease is { Length: > 0 } pre
            ? $"{Major}.{Minor}.{Patch}-{pre}"
            : $"{Major}.{Minor}.{Patch}";

    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var count = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < count; i++)
        {
            var l = leftParts[i];
            var r = rightParts[i];
            var lIsNum = int.TryParse(l, out var lNum) && lNum >= 0;
            var rIsNum = int.TryParse(r, out var rNum) && rNum >= 0;

            int cmp;
            if (lIsNum && rIsNum)
            {
                cmp = lNum.CompareTo(rNum);
            }
            else if (lIsNum != rIsNum)
            {
                // Numeric identifiers always have lower precedence than non-numeric identifiers.
                cmp = lIsNum ? -1 : 1;
            }
            else
            {
                cmp = string.CompareOrdinal(l, r);
            }

            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }
}

/// <summary>Version parsing, comparison, display formatting, and platform RID helpers.</summary>
public static class AppVersion
{
    public static bool TryParse(string? raw, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        // Strip SemVer build metadata (+commitSha).
        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        string? prerelease = null;
        var dashIndex = trimmed.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = trimmed[(dashIndex + 1)..];
            if (string.IsNullOrWhiteSpace(prerelease))
            {
                return false;
            }

            trimmed = trimmed[..dashIndex];
        }

        var parts = trimmed.Split('.');
        if (parts.Length is not (3 or 4))
        {
            return false;
        }

        if (!int.TryParse(parts[0], out var major) || major < 0 ||
            !int.TryParse(parts[1], out var minor) || minor < 0 ||
            !int.TryParse(parts[2], out var patch) || patch < 0)
        {
            return false;
        }

        // Accept 4-part AssemblyVersion fallbacks (e.g. "1.0.0.0") only when the revision is 0.
        if (parts.Length == 4 && (!int.TryParse(parts[3], out var rev) || rev != 0))
        {
            return false;
        }

        version = new SemanticVersion(major, minor, patch, prerelease);
        return true;
    }

    public static bool IsNewer(string? currentVersion, string? candidateVersion) =>
        TryParse(currentVersion, out var current) &&
        TryParse(candidateVersion, out var candidate) &&
        candidate.CompareTo(current) > 0;

    public static string NormalizeDisplay(string? informationalVersion, Version? assemblyVersion)
    {
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var stripped = informationalVersion.Split('+')[0].Trim();
            if (stripped.Length > 0)
            {
                return stripped;
            }
        }

        return assemblyVersion is not null
            ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(assemblyVersion.Build, 0)}"
            : "unknown";
    }

    public static string CurrentPlatformRid() =>
        RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
}
