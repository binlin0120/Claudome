using System.IO;
using System.Security.Principal;

namespace Claudome.Transport;

/// <summary>
/// Shared mount-point selection, volume ACL SDDL construction, and reparse guards
/// shared between the guest drive agent and offline tests.
/// </summary>
public static class SharedDriveMountPolicy
{
    public const string PreferredDriveLetter = "S:";
    public const string MountManagerPrefix = @"\\.\";

    public static string? SelectMountPoint(IEnumerable<string> existingDrives)
    {
        var used = new HashSet<char>();
        foreach (var drive in existingDrives)
        {
            if (string.IsNullOrWhiteSpace(drive)) continue;
            var trimmed = drive.Trim();
            if (trimmed.StartsWith(MountManagerPrefix, StringComparison.Ordinal))
                trimmed = trimmed[MountManagerPrefix.Length..];
            if (trimmed.Length > 0 && char.IsAsciiLetter(trimmed[0]))
                used.Add(char.ToUpperInvariant(trimmed[0]));
        }

        if (!used.Contains('S')) return MountManagerPrefix + PreferredDriveLetter;
        for (var letter = 'Z'; letter >= 'D'; letter--)
        {
            if (letter != 'S' && !used.Contains(letter))
                return $"{MountManagerPrefix}{letter}:";
        }
        return null;
    }

    public static string NormalizeReportedDrive(string? mountPoint)
    {
        if (string.IsNullOrWhiteSpace(mountPoint)) return "";
        var trimmed = mountPoint.Trim();
        return trimmed.StartsWith(MountManagerPrefix, StringComparison.Ordinal)
            ? trimmed[MountManagerPrefix.Length..]
            : trimmed;
    }

    public static string BuildVolumeSecuritySddl(string? allowedUserSid)
    {
        var extra = "";
        if (!string.IsNullOrWhiteSpace(allowedUserSid))
        {
            var sid = new SecurityIdentifier(allowedUserSid.Trim());
            if (!sid.IsWellKnown(WellKnownSidType.LocalSystemSid) &&
                !sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
            {
                extra = $"(A;;FA;;;{sid.Value})";
            }
        }
        return $"O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA){extra}";
    }

    public static bool HasReparsePointInHierarchy(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (!Path.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        }
        return false;
    }
}
