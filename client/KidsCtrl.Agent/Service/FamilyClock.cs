using System.Diagnostics;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Reports whether Windows' time zone matches the family's, and sets it with tzutil when the parent presses "Fix time
/// zone!" (once per press) or the setup window asks. Never by itself: a family that travels with the PC can want Windows
/// on local time.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FamilyClock(AgentStore store, ILogger log)
{
    const string FixedAtMeta = "time_zone_fix_applied";
    readonly object _lock = new();
    string? _familyIana;
    string? _familyWindowsId;
    string? _fixError;

    /// <summary>Notes the family's zone, and acts on a "Fix time zone!" this PC has not acted on yet.</summary>
    public void Apply(Policy policy)
    {
        var family = policy.Family;
        lock (_lock)
        {
            _familyIana = family?.TimeZone;
            _familyWindowsId = ToWindowsId(_familyIana);
        }
        if (family?.FixTimeZoneAt is { } pressed && (FixedAt is not { } done || pressed > done))
        {
            var error = SetToFamily("the parent's \"Fix time zone!\"");
            lock (_lock) _fixError = error;
            store.SetMeta(FixedAtMeta, Timestamps.ToText(pressed));
        }
    }

    DateTimeOffset? FixedAt => store.GetMeta(FixedAtMeta) is { } s ? Timestamps.Parse(s) : null;

    /// <summary>Null when done, else why not.</summary>
    public string? SetToFamily(string why)
    {
        string? iana, windowsId;
        lock (_lock) { iana = _familyIana; windowsId = _familyWindowsId; }
        if (iana is null) return "the family's time zone isn't known yet.";
        if (windowsId is null) return $"Windows has no time zone that matches {iana}.";
        TimeZoneInfo.ClearCachedData();
        if (string.Equals(TimeZoneInfo.Local.Id, windowsId, StringComparison.OrdinalIgnoreCase)) return null;
        var before = TimeZoneInfo.Local.Id;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tzutil.exe"), $"/s \"{windowsId}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return "Windows didn't answer in time."; }
            if (p.ExitCode != 0) return $"Windows refused ({output.Trim()})";
        }
        catch (Exception ex) { return ex.Message; }
        TimeZoneInfo.ClearCachedData();
        log.LogInformation("Set Windows' time zone from {Before} to {After} ({Why})", before, windowsId, why);
        lock (_lock) _fixError = null;
        return null;
    }

    /// <summary>For the status the server gets.</summary>
    public FamilyStatus Describe()
    {
        lock (_lock)
        {
            return new FamilyStatus
            {
                TimeZoneMatches = _familyWindowsId is null ? null : string.Equals(TimeZoneInfo.Local.Id, _familyWindowsId, StringComparison.OrdinalIgnoreCase),
                FamilyTimeZoneWindowsId = _familyWindowsId,
                TimeZoneFixedAt = FixedAt,
                TimeZoneFixError = _fixError,
            };
        }
    }

    /// <summary>IANA ID and Windows' name, for the setup window.</summary>
    public (string? Iana, string? Name) Family()
    {
        lock (_lock)
        {
            string? name = null;
            if (_familyWindowsId != null)
                try { name = TimeZoneInfo.FindSystemTimeZoneById(_familyWindowsId).DisplayName; } catch (TimeZoneNotFoundException) { }
            return (_familyIana, name);
        }
    }

    static string? ToWindowsId(string? iana) =>
        iana is null ? null : TimeZoneInfo.TryConvertIanaIdToWindowsId(iana, out var id) ? id : null;
}
