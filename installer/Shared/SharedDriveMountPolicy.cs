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

    public static void WriteAtomicUtf8(string destination, string content)
    {
        var tmp = destination + ".new";
        File.WriteAllText(tmp, content);
        File.Move(tmp, destination, true);
    }

    /// <summary>
    /// Writes an optional non-privileged user mirror status file safely; symlinked paths
    /// or mirror I/O failures never throw so the protected SYSTEM mount agent keeps running.
    /// </summary>
    public static bool TryWriteMirrorStatus(string? mirrorStatusPath, string json)
    {
        if (string.IsNullOrWhiteSpace(mirrorStatusPath)) return false;
        try
        {
            var full = Path.GetFullPath(mirrorStatusPath);
            if (!string.Equals(Path.GetFileName(full), "status.json", StringComparison.OrdinalIgnoreCase)) return false;
            if (HasReparsePointInHierarchy(full)) return false;
            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            var tmp = full + ".new";
            if (HasReparsePointInHierarchy(tmp)) return false;
            File.WriteAllText(tmp, json);
            if (HasReparsePointInHierarchy(full))
            {
                try { File.Delete(tmp); } catch { }
                return false;
            }
            File.Move(tmp, full, true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
