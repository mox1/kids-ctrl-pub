using System.Text;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

// Synced settings: one set of rules, website and downtime settings for all PCs (Store.SyncSetting). The store reads and
// writes that one set for any PC. This part sends a change to every PC it touches, and works out what a joining PC adds.
public sealed partial class PolicyService
{
    public bool Synced => store.Synced();

    /// <summary>
    /// The welcome wizard's choice, made once. It cannot be made after the first setup or once a PC is paired.
    /// </summary>
    public void ChooseSync(bool synced, Tx tx)
    {
        if (store.SyncChoice(tx) is { } chosen)
        {
            if (chosen == synced) return;
            throw AdminException.Conflict("Whether your PCs share settings can't be changed.");
        }
        if (store.GetSetting(OnboardingSetting, tx) != null || store.ListDevices(tx).Count > 0)
            throw AdminException.Conflict("Each PC on this server has its own settings. Sharing settings can only be chosen on a new server.");
        store.SetSetting(Store.SyncSetting, synced ? "1" : "0", tx);
    }

    /// <summary>
    /// The PC named, or with synced settings every PC (<paramref name="id"/> can then be null: House rules).
    /// </summary>
    IReadOnlyList<DeviceRow> PcsOf(string? id)
    {
        if (store.Synced())
        {
            if (id != null) Device(id);
            return store.ListDevices();
        }
        return [Device(id ?? throw AdminException.Conflict("On this server each PC has its own settings: change them on the PC's page."))];
    }

    /// <summary>A change on a PC's page, or under House rules (no PC). Returns that PC's new revision, or 0.</summary>
    async Task<long> PublishForAsync(string? id, string reason, Action<Tx> change)
    {
        if (id != null) return await PublishAsync(id, reason, change);
        await PublishSharedAsync(reason, change);
        return 0;
    }

    /// <summary>
    /// A shared change under House rules: every PC whose policy it touches gets a new revision in the same transaction.
    /// Returns how many did.
    /// </summary>
    public async Task<int> PublishSharedAsync(string reason, Action<Tx> change)
    {
        List<(string Id, long Revision)> published;
        await _lock.WaitAsync();
        try
        {
            using var tx = store.Begin();
            change(tx);
            published = PublishChanged(tx, null, reason);
            tx.Commit();
        }
        finally { _lock.Release(); }
        await AnnounceAsync(published, reason);
        return published.Count;
    }

    /// <summary>
    /// A new revision for every PC (but <paramref name="exceptId"/>, which the caller publishes) whose policy changed.
    /// </summary>
    List<(string Id, long Revision)> PublishChanged(Tx tx, string? exceptId, string reason)
    {
        var published = new List<(string, long)>();
        if (!store.Synced(tx)) return published;
        var from = exceptId is null ? null : store.GetDevice(exceptId, tx)?.Name;
        foreach (var dev in store.ListDevices(tx))
        {
            if (dev.Id == exceptId || !PolicyChanged(dev, tx)) continue;
            published.Add((dev.Id, PublishIn(tx, dev.Id, from is null ? reason : $"{from}: {reason}")));
        }
        return published;
    }

    /// <summary>False before the PC's first policy.</summary>
    bool PolicyChanged(DeviceRow dev, Tx tx)
    {
        if (store.GetRevision(dev.Id, null, tx) is not { } latest) return false;
        var sent = Encoding.UTF8.GetString(Convert.FromBase64String(SignedPolicy.Parse(latest.EnvelopeJson).Payload));
        var now = Build(dev, latest.Revision, tx);
        now.IssuedAt = Policy.Parse(sent).IssuedAt;
        return now.ToJson() != sent;
    }

    async Task AnnounceAsync(List<(string Id, long Revision)> published, string reason)
    {
        foreach (var (id, revision) in published)
        {
            log.LogInformation("Device {Device}: policy revision {Revision} ({Reason})", id, revision, reason);
            await hub.SendAsync(id, new WsMessage { Type = WsMessage.PolicyChanged, Revision = revision });
        }
    }

    /// <summary>
    /// Synced settings: one schedule for every PC on the family's time zone, with Windows' name for it where known.
    /// </summary>
    public DowntimeSettings Schedule(DowntimeSettings schedule, Tx? tx = null)
    {
        var d = schedule.ScheduleOnly();
        if (!store.Synced(tx)) return d;
        var iana = FamilyTimeZone(tx);
        d.TimeZoneIana = iana;
        d.TimeZone = TimeZoneInfo.TryConvertIanaIdToWindowsId(iana, out var windows) ? windows : null;
        d.TimeZoneName = iana.Replace('_', ' ');
        return d;
    }

    /// <summary>Synced settings only.</summary>
    public SharedSettings Shared()
    {
        RequireSynced();
        return store.GetShared();
    }

    void RequireSynced()
    {
        if (!store.Synced()) throw AdminException.Conflict("On this server each PC has its own settings: change them on the PC's page.");
    }

    /// <summary>
    /// The patch's per-PC fields are ignored. Returns how many PCs got a new revision. With no PC yet, the settings wait
    /// for the first one.
    /// </summary>
    public async Task<int> ChangeSharedSettingsAsync(DevicePatch patch)
    {
        RequireSynced();
        var now = store.GetShared();
        var changes = new List<string>();
        var (web, youTube, downtime, limits) = SectionChanges(patch, now.Web, now.YouTube, now.Downtime, now.Limits, null, changes);
        var browsers = BrowsersChange(null, patch, changes);
        if (changes.Count == 0) return 0;
        return await PublishSharedAsync("Changed " + string.Join(", ", changes), tx =>
        {
            var fresh = store.GetShared(tx);
            if (web != null) fresh.Web = web;
            if (youTube != null) fresh.YouTube = youTube;
            if (downtime != null) fresh.Downtime = downtime;
            if (limits != null) fresh.Limits = limits;
            store.SaveShared(fresh, tx);
            if (browsers is { } on) SetOtherBrowsersBlocked(null, on, tx);
        });
    }

    /// <summary>
    /// A joining PC ticked "Install the extension in Firefox": it is on for every PC then, and youtube.com is allowed
    /// unless the website lists have a rule for it.
    /// </summary>
    public void TurnExtensionOn(Tx tx)
    {
        var shared = store.GetShared(tx);
        if (shared.YouTube.InstallExtension) return;
        shared.YouTube.InstallExtension = true;
        shared.Web.AllowUnlisted(YouTubeSettings.Site);
        store.SaveShared(shared, tx);
    }

    // ------------------------------------------------------------------ rules for any account

    /// <summary>
    /// The rule for that place in any account's profile (<see cref="WinPath.AnyAccount"/>). Shared rules are written this
    /// way, because a child's account has another name on another PC.
    /// </summary>
    public static ProgramRule AnyAccount(ProgramRule r)
    {
        if (r.Type == RuleType.Path) r.Value = WinPath.AnyAccount(r.Value);
        else if (r.Type == RuleType.Conditions && r.Conditions != null)
            foreach (var c in new[] { r.Conditions, r.Conditions.Except })
                if (c?.Paths != null) c.Paths = c.Paths.Select(WinPath.AnyAccount).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return r;
    }

    /// <summary>With synced settings, written for any account's profile.</summary>
    public List<RuleChoice> RuleChoicesFor(InventoryItem item, RuleAction action, InventoryItem? startedBy = null) =>
        RuleChoices.For(item, action, anyAccount: store.Synced(), startedBy);

    // ------------------------------------------------------------------ a PC joins

    /// <summary>
    /// The rules a PC's first scan adds, and (synced settings) the blocks kept from other PCs. With synced settings only
    /// programs that no rule decides yet get a rule, and what a rule already blocks stays blocked on the new PC.
    /// </summary>
    (List<ProgramRule> Add, List<(ProgramRule Rule, KeptBlock Why)> Kept) JoinRules(DeviceRow joining, List<InventoryItem> programs,
        IEnumerable<DeviceUser> users, Tx tx)
    {
        bool synced = store.Synced(tx);
        var existing = store.GetRules(joining.Id, tx);
        IEnumerable<InventoryItem> undecided = programs;
        if (synced && existing.Count > 0)
        {
            var decided = ChildMatcher(joining, existing);
            undecided = programs.Where(p => Evaluate(decided, p).Rule is null).ToList();
        }
        var initial = InitialPolicyBuilder.Build(undecided, users, anyAccount: synced);
        var keys = existing.Select(r => r.MatchKey).ToHashSet();
        var toAdd = initial.Rules.Where(r => keys.Add(r.MatchKey)).ToList();
        var kept = synced ? KeepBlocked(joining, programs, existing, toAdd, tx) : [];
        return (toAdd, kept);
    }

    /// <summary>
    /// A refusal counts as a block. A program that another PC refused (<see cref="Refused"/>) would become allowed
    /// everywhere by the joining PC's rules, so it gets a block rule instead. So does the joining PC's own copy
    /// (<see cref="SameProgram"/>), unless a rule from before the join allows it. The Rules tab shows these blocks first
    /// until a parent reviews them. Can take rules out of <paramref name="toAdd"/>.
    /// </summary>
    List<(ProgramRule Rule, KeptBlock Why)> KeepBlocked(DeviceRow joining, List<InventoryItem> joiningPrograms, List<ProgramRule> existing,
        List<ProgramRule> toAdd, Tx tx)
    {
        var kept = new List<(ProgramRule Rule, KeptBlock Why)>();
        if (toAdd.Count == 0) return kept;
        var after = existing.Concat(toAdd).ToList();
        var refused = new Dictionary<string, KeptBlock>(StringComparer.OrdinalIgnoreCase);

        bool Keep(InventoryItem item, KeptBlock why)
        {
            var rule = RuleChoices.For(item, RuleAction.Block, anyAccount: true).FirstOrDefault(c => c.Recommended)?.Rule
                       ?? new ProgramRule { Type = RuleType.Path, Value = WinPath.AnyAccount(item.Path) };
            rule.Action = RuleAction.Block;
            rule.Source = RuleSource.Parent;
            rule.Description = $"Kept blocked when {why.Joined} joined: {why.Program} was blocked on {why.BlockedOn}" + (why.Copy is null ? "" : $" ({why.Path})");
            if (existing.Any(r => r.MatchKey == rule.MatchKey) || kept.Any(k => k.Rule.MatchKey == rule.MatchKey)) return false;
            // The joining PC's own rule on exactly this goes, because the block is what stands.
            toAdd.RemoveAll(r => r.MatchKey == rule.MatchKey);
            after.RemoveAll(r => r.MatchKey == rule.MatchKey);
            after.Add(rule);
            kept.Add((rule, why));
            return true;
        }

        foreach (var other in store.ListDevices(tx).Where(d => d.Id != joining.Id && d.InitialPolicy && d.DefaultAction == RuleAction.Block))
        {
            var was = ChildMatcher(other, existing);
            var now = ChildMatcher(other, after);
            foreach (var (item, wasDenied) in Refused(other, was, tx))
            {
                var then = Evaluate(now, item);
                var why = new KeptBlock
                {
                    Program = item.Title, Path = item.Path, BlockedOn = other.Name, Joined = joining.Name, JoinedId = joining.Id,
                    Denied = wasDenied, AllowedBy = !then.Block && then.Rule is { } r ? RuleText.Sentence(r) : null, At = Now,
                };
                if (SameProgram(item) is { } key) refused.TryAdd(key, why);
                // The joining PC's rules would allow it here (unless a block kept just now covers it already).
                if (!then.Block && Keep(item, why)) now = ChildMatcher(other, after);
            }
        }

        // The joining PC's own copy of each: blocked too, unless a rule from before the join allows it (that was a decision).
        if (refused.Count > 0)
        {
            var before = ChildMatcher(joining, existing);
            var mine = ChildMatcher(joining, after);
            foreach (var item in joiningPrograms)
            {
                if (SameProgram(item) is not { } key || !refused.TryGetValue(key, out var why) || Evaluate(before, item).Rule is not null) continue;
                var now = Evaluate(mine, item);
                if (now.Block) continue;
                var copy = new KeptBlock
                {
                    Program = why.Program, Path = why.Path, BlockedOn = why.BlockedOn, Joined = why.Joined, JoinedId = why.JoinedId, Denied = why.Denied,
                    Copy = item.Path, AllowedBy = now.Rule is { } r ? RuleText.Sentence(r) : null, At = Now,
                };
                if (Keep(item, copy)) mine = ChildMatcher(joining, after);
            }
        }
        return kept;
    }

    /// <summary>
    /// Programs blocked only because nothing allows them, and either a parent denied a request for them or they appeared
    /// after the first scan. What was there at the first scan without a rule was never put to the parent, so it is not a refusal.
    /// </summary>
    List<(InventoryItem Item, bool Denied)> Refused(DeviceRow pc, ProgramMatcher matcher, Tx tx)
    {
        var rows = store.GetInventory(pc.Id, tx: tx);
        if (rows.Count == 0) return [];
        var firstScan = rows.Min(r => r.FirstSeen);
        var denied = store.DeniedPrograms(pc.Id, tx);
        return rows.Where(r => r.FirstSeen > firstScan || denied.Contains(r.Item.Path))
            .Where(r => Evaluate(matcher, r.Item) is { Block: true, Level: DecisionLevel.Default })
            .Select(r => (r.Item, denied.Contains(r.Item.Path))).ToList();
    }

    /// <summary>The Store package, or the file name with its publisher, or (unsigned) the file name with its size.</summary>
    static string? SameProgram(InventoryItem item)
    {
        if (item.PackageFamilyName is { Length: > 0 } pfn) return "package:" + pfn;
        if (string.IsNullOrWhiteSpace(item.Path)) return null;
        var facts = item.ToFileFacts();
        var signer = facts.IsSigned ? facts.Signer?.RuleValue() : null;
        return signer != null ? $"{item.FileName}|{signer}" : item.Size > 0 ? $"{item.FileName}|{item.Size}" : null;
    }

    /// <summary>
    /// "Allow on all PCs" on a kept block: the block goes, and what it covered is allowed on every PC, by the joining PC's
    /// rules where they reach, else by the recommended rule. Returns how many PCs got a new revision.
    /// </summary>
    public async Task<int> AllowKeptAsync(string ruleId)
    {
        RequireSynced();
        var rule = store.GetRule(null, ruleId) ?? throw AdminException.NotFound("Rule");
        var kept = store.GetRuleOrigin(ruleId)?.Kept ?? throw AdminException.Conflict("This rule isn't a block that was kept when a PC joined.");
        var after = store.GetRules(null).Where(r => r.Id != ruleId).ToList();
        var add = new List<ProgramRule>();
        foreach (var pc in store.ListDevices())
            foreach (var item in store.GetInventory(pc.Id).Select(r => r.Item))
            {
                if (!Matches(rule, item) && !string.Equals(item.Path, kept.Path, StringComparison.OrdinalIgnoreCase)) continue;
                var d = Evaluate(ChildMatcher(pc, after), item);
                if (!d.Block || d.Level != DecisionLevel.Default) continue;   // allowed now, or another rule's to decide
                if (RuleChoicesFor(item, RuleAction.Allow).FirstOrDefault(c => c.Recommended)?.Rule is not { } allow || after.Any(r => r.MatchKey == allow.MatchKey)) continue;
                allow.Source = RuleSource.Parent;
                allow.Description = $"Allowed on all PCs: {kept.Program} (it was kept blocked when {kept.Joined} joined)";
                add.Add(allow);
                after.Add(allow);
            }
        return await PublishSharedAsync($"Allowed {kept.Program} on all PCs (removed {rule})", tx =>
        {
            store.DeleteRule(null, ruleId, tx);
            store.AddRules(null, add, Now, tx);
        });
    }

    /// <summary>"Keep blocked" on a kept block: it stays as one of the parent's own rules.</summary>
    public void MarkKeptReviewed(string ruleId)
    {
        RequireSynced();
        if (store.GetRule(null, ruleId) is null) throw AdminException.NotFound("Rule");
        var kept = store.GetRuleOrigin(ruleId)?.Kept ?? throw AdminException.Conflict("This rule isn't a block that was kept when a PC joined.");
        if (kept.ReviewedAt != null) return;
        kept.ReviewedAt = Now;
        store.SetRuleKept(ruleId, kept);
    }
}
