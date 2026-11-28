using System.IO;

namespace ClaudeSetup;

/// <summary>
/// Persisted, verifiable consent scope bound to a concrete task identity, directory,
/// VM identity, Windows media hash/index, and scope version so same-environment resumes
/// never force repetitive re-checking while any scope expansion or target change
/// strictly invalidates prior consent.
/// </summary>
public sealed class ConsentScopeRecord
{
    public const int LegacyScopeVersion = 1;
    public const int CurrentScopeVersion = 2; // v2 includes explicit new-VM WFP/firewall drop audit enablement

    public string WorkspaceId { get; set; } = "";
    public string NormalizedRoot { get; set; } = "";
    public string VmId { get; set; } = "";
    public string VmName { get; set; } = "";
    public string IsoSha256 { get; set; } = "";
    public int WindowsImageIndex { get; set; }
    public int ScopeVersion { get; set; }
    public bool ChangesAccepted { get; set; }
    public bool BlockAuditAuthorized { get; set; }
    public bool WindowsLicenseAccepted { get; set; }
    public DateTime? AcceptedUtc { get; set; }
}

public static class ConsentScopePolicy
{
    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path.Trim()).TrimEnd('\\'); }
        catch { return path.Trim().TrimEnd('\\'); }
    }

    public static ConsentScopeRecord Capture(
        SessionState state,
        bool acceptChanges,
        bool acceptWindowsLicense,
        bool authorizeBlockAudit,
        int scopeVersion = ConsentScopeRecord.CurrentScopeVersion)
    {
        return new ConsentScopeRecord
        {
            WorkspaceId = state.Options.WorkspaceId ?? "",
            NormalizedRoot = NormalizePath(state.Options.Root),
            VmId = state.VmId ?? "",
            VmName = state.Options.VmName ?? "",
            IsoSha256 = (state.Options.IsoSha256 ?? "").Trim().ToLowerInvariant(),
            WindowsImageIndex = state.Options.WindowsImageIndex,
            ScopeVersion = acceptChanges ? scopeVersion : 0,
            ChangesAccepted = acceptChanges,
            BlockAuditAuthorized = acceptChanges && authorizeBlockAudit,
            WindowsLicenseAccepted = acceptWindowsLicense,
            AcceptedUtc = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Determines whether the loaded task's prior installation/change scope consent can be
    /// safely restored without asking the user to re-check on Step 6.
    /// </summary>
    public static bool CanRestoreChangesConsent(
        SessionState state,
        string currentRoot,
        string currentVmName,
        int requiredScopeVersion = ConsentScopeRecord.CurrentScopeVersion)
    {
        var rec = state.Options.ConsentScope;
        if (rec is null || !rec.ChangesAccepted) return false;
        if (string.IsNullOrWhiteSpace(state.Options.WorkspaceId) ||
            !string.Equals(rec.WorkspaceId, state.Options.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(rec.NormalizedRoot, NormalizePath(currentRoot), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(rec.VmName, (currentVmName ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(state.VmId) && !string.IsNullOrEmpty(rec.VmId) &&
            !string.Equals(rec.VmId, state.VmId, StringComparison.OrdinalIgnoreCase))
            return false;
        // For an already created/configured VM resuming normal operations, legacy scope v1 is sufficient
        // to avoid breaking existing tasks; for brand-new VMs or expanded audit scope, require current version.
        var minVersion = string.IsNullOrEmpty(state.VmId)
            ? requiredScopeVersion
            : ConsentScopeRecord.LegacyScopeVersion;
        return rec.ScopeVersion >= minVersion;
    }

    /// <summary>
    /// Determines whether prior Windows license confirmation can be safely restored.
    /// Already-installed VMs do not require re-confirming Windows installation license for daily operations.
    /// </summary>
    public static bool CanRestoreLicenseConsent(
        SessionState state,
        string currentIsoSha256,
        int currentImageIndex)
    {
        if (state.Completed.Contains("windows-started") || !string.IsNullOrEmpty(state.VmId))
        {
            return state.Options.AcceptWindowsLicense || state.Options.ConsentScope?.WindowsLicenseAccepted == true;
        }
        var rec = state.Options.ConsentScope;
        if (rec is null || !rec.WindowsLicenseAccepted) return false;
        if (!string.Equals(rec.WorkspaceId, state.Options.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            return false;
        var sha = (currentIsoSha256 ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(sha) || !string.Equals(rec.IsoSha256, sha, StringComparison.OrdinalIgnoreCase))
            return false;
        return rec.WindowsImageIndex == currentImageIndex;
    }

    /// <summary>
    /// Only enables guest WFP drop auditing during initial/authorized fresh-VM provisioning when
    /// the user explicitly consented to scope version 2 (never inferred from legacy AcceptChanges=true).
    /// </summary>
    public static bool ShouldEnableNewVmBlockAudit(SetupOptions options, bool resumeNetwork)
    {
        if (resumeNetwork) return false;
        var rec = options.ConsentScope;
        return options.AcceptChanges &&
               rec is { ChangesAccepted: true, BlockAuditAuthorized: true } &&
               rec.ScopeVersion >= ConsentScopeRecord.CurrentScopeVersion;
    }
}
