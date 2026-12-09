using System.Text.Json;
using System.Text.Json.Serialization;

namespace KidsCtrl.Shared;

/// <summary>
/// A "conditions" rule: every condition that is set must hold, and within one condition any value will do.
/// <see cref="Except"/> leaves out programs that match all of its conditions. For example:
/// <code>{ "paths": [ "C:\\Program Files (x86)\\Mozilla Maintenance Service\\*" ], "signers": [ "O=Mozilla Corporation" ] }</code>
/// </summary>
public sealed class RuleConditions
{
    /// <summary>"C:\Games\*" is a folder and its subfolders, "C:\Games\x.exe" one file.</summary>
    public List<string>? Paths { get; set; }
    /// <summary>Also compared with the OriginalFileName, so a renamed copy still matches. Wildcards allowed.</summary>
    public List<string>? Names { get; set; }
    /// <summary>Package family names. Wildcards allowed.</summary>
    public List<string>? Packages { get; set; }
    /// <summary>Same forms as a signer rule ("Mozilla Corporation", "O=Valve Corp.").</summary>
    public List<string>? Signers { get; set; }
    /// <summary>The issuer of the signer's certificate.</summary>
    public List<string>? Issuers { get; set; }
    /// <summary>true: Windows verifies the signature. false: it does not. Null: either.</summary>
    public bool? Signed { get; set; }
    /// <summary>true: only administrators can change the folder. false: the child can. Null: either.</summary>
    public bool? AdminOnlyFolder { get; set; }
    /// <summary>"…except …". No exceptions inside exceptions.</summary>
    public RuleConditions? Except { get; set; }
    /// <summary>
    /// Conditions this version does not know: a rule with any is unsupported, so it never matches more widely than written.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    [JsonIgnore]
    public bool HasUnknown => Unknown is { Count: > 0 };

    /// <summary>Path, name or package: the rule counts as program-level (see ProgramMatcher).</summary>
    [JsonIgnore]
    public bool IsProgramLevel => Paths is { Count: > 0 } || Names is { Count: > 0 } || Packages is { Count: > 0 };

    [JsonIgnore]
    public bool HasAny => Paths is { Count: > 0 } || Names is { Count: > 0 } || Packages is { Count: > 0 } || Signers is { Count: > 0 } ||
                          Issuers is { Count: > 0 } || Signed != null || AdminOnlyFolder != null;

    /// <summary>Empty lists dropped, values trimmed and de-duplicated (what gets stored).</summary>
    public RuleConditions Clean()
    {
        static List<string>? C(List<string>? xs)
        {
            var list = xs?.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return list is { Count: > 0 } ? list : null;
        }
        var except = Except?.Clean();
        return new RuleConditions
        {
            Paths = C(Paths)?.Select(WinPath.Normalize).ToList(), Names = C(Names), Packages = C(Packages), Signers = C(Signers),
            Issuers = C(Issuers), Signed = Signed, AdminOnlyFolder = AdminOnlyFolder,
            Except = except is { HasAny: true } ? except : null,
            Unknown = HasUnknown ? Unknown : null, // kept, so the rule check refuses it rather than it matching more widely
        };
    }

    /// <summary>Cheap conditions first (path, package, folder); the file is only read when they hold.</summary>
    public bool Matches(ProgramFacts p, Lazy<FileFacts> file, out string why)
    {
        why = "";
        if (!MatchesAll(p, file, out var parts)) return false;
        if (Except is { HasAny: true } && Except.MatchesAll(p, file, out _)) return false;
        why = string.Join(", ", parts);
        return true;
    }

    bool MatchesAll(ProgramFacts p, Lazy<FileFacts> file, out List<string> why)
    {
        why = new List<string>();
        var path = WinPath.Normalize(p.ImagePath!);
        if (Paths is { Count: > 0 })
        {
            if (!Paths.Any(g => Glob.IsMatch(WinPath.Normalize(g.Trim()), path))) return false;
            why.Add($"path '{path}'");
        }
        if (Packages is { Count: > 0 })
        {
            if (p.PackageFamilyName is not string pfn || !Packages.Any(g => Glob.IsMatch(g.Trim(), pfn))) return false;
            why.Add($"package '{pfn}'");
        }
        if (AdminOnlyFolder is { } adminOnly)
        {
            if (WinPath.IsAdminOnlyFolder(path) != adminOnly) return false;
            why.Add(adminOnly ? "in a folder only administrators can change" : "in a folder the child can change");
        }
        if (Names is { Count: > 0 })
        {
            var name = WinPath.FileName(path);
            if (Names.Any(g => Glob.IsMatch(g.Trim(), name))) why.Add($"file name '{name}'");
            else if (file.Value.OriginalFileName is string orig && Names.Any(g => Glob.IsMatch(g.Trim(), orig))) why.Add($"OriginalFileName '{orig}'");
            else return false;
        }
        if (Signed is { } signed || Signers is { Count: > 0 } || Issuers is { Count: > 0 })
        {
            var fi = file.Value;
            if (Signed is { } s && fi.IsSigned != s) return false;
            if (Signed == true) why.Add("signed");
            if (Signed == false) why.Add("not signed");
            if (Signers is { Count: > 0 })
            {
                if (!fi.IsSigned || fi.Signer is null || !Signers.Any(v => DnPattern.Matches(fi.Signer, v))) return false;
                why.Add($"signer '{fi.Signer.Dn}'");
            }
            if (Issuers is { Count: > 0 })
            {
                if (!fi.IsSigned || fi.Issuer is null || !Issuers.Any(v => DnPattern.Matches(fi.Issuer, v))) return false;
                why.Add($"issuer '{fi.Issuer.Dn}'");
            }
        }
        return true;
    }

    /// <summary>For logs and the policy history: "path=C:\x\* and signer=O=Mozilla Corporation except name=y.exe".</summary>
    public string ToText()
    {
        var parts = new List<string>();
        void L(string key, List<string>? xs) { if (xs is { Count: > 0 }) parts.Add($"{key}={string.Join(" | ", xs)}"); }
        L("path", Paths); L("name", Names); L("package", Packages); L("signer", Signers); L("issuer", Issuers);
        if (Signed is { } s) parts.Add(s ? "signed" : "unsigned");
        if (AdminOnlyFolder is { } a) parts.Add(a ? "admin-only folder" : "user-writable folder");
        var text = string.Join(" and ", parts);
        return Except is { HasAny: true } ? $"{text} except {Except.ToText()}" : text;
    }
}

/// <summary>Rules in plain words, for the parent: "Allow every program in C:\Games\ and its subfolders that Valve signed."</summary>
public static class RuleText
{
    public static string Sentence(ProgramRule r)
    {
        var text = Words(r);
        // A publisher like "Valve Corp." already ends the sentence.
        bool publisherDot = text.EndsWith("..");
        if (publisherDot) text = text[..^1];
        return r.AllowsChildren ? (publisherDot ? text : text[..^1]) + ", and any program it starts (and what those start)." : text;
    }

    static string Words(ProgramRule r)
    {
        var verb = r.Action switch { RuleAction.Allow => "Allow", RuleAction.Block => "Block", _ => "Allow or block" };
        var v = r.Value.Trim();
        return r.Type switch
        {
            RuleType.Path when FolderOf(v) is { } folder => $"{verb} every program in {folder} and its subfolders.",
            RuleType.Path when AnyAccountFolder(v) is { } folder => $"{verb} every program in {folder} and its subfolders.",
            RuleType.Path when AnyAccountFile(v) is { } file => $"{verb} the program {file}.",
            RuleType.Path when Glob.HasWildcards(v) => $"{verb} every program whose full path matches {v}.",
            RuleType.Path => $"{verb} the program {v}.",
            RuleType.Name => $"{verb} any program named {v} (also a renamed copy of it).",
            RuleType.Package => $"{verb} the app package {v}.",
            RuleType.Signer => $"{verb} every program signed by {Publisher(v)}.",
            RuleType.Issuer => $"{verb} every program whose certificate {Publisher(v)} issued.",
            RuleType.Conditions when r.Conditions is { HasAny: true } c => $"{verb} {Describe(c)}.",
            _ => $"{verb}: this rule has nothing to match on.",
        };
    }

    /// <summary>"C:\Games\*" -> "C:\Games\". Null for anything else.</summary>
    public static string? FolderOf(string pathGlob)
    {
        var p = WinPath.Normalize(pathGlob.Trim());
        return p.EndsWith(@"\*") && !Glob.HasWildcards(p[..^1]) ? p[..^1] : null;
    }

    /// <summary>"C:\Users\*\AppData\Local\X\*" -> "any account's AppData\Local\X\". Null for anything else.</summary>
    public static string? AnyAccountFolder(string pathGlob) =>
        WinPath.AnyAccountRest(pathGlob) is { } rest && rest.EndsWith(@"\*") && !Glob.HasWildcards(rest[..^1]) ? "any account's " + rest[..^1] : null;

    /// <summary>"C:\Users\*\Desktop\x.exe" -> "any account's Desktop\x.exe". Null for anything else.</summary>
    public static string? AnyAccountFile(string pathGlob) =>
        WinPath.AnyAccountRest(pathGlob) is { } rest && !Glob.HasWildcards(rest) ? "any account's " + rest : null;

    /// <summary>"CN=Valve Corp., O=Valve Corp." -> "Valve Corp.". A plain name stays as it is.</summary>
    public static string Publisher(string dn)
    {
        var fields = DnPattern.Parse(dn);
        if (fields is null) return dn.Trim();
        return fields.FirstOrDefault(f => f.Key == "O").Pattern ?? fields.FirstOrDefault(f => f.Key == "CN").Pattern ?? dn.Trim();
    }

    static string Or(IEnumerable<string> xs)
    {
        var list = xs.ToList();
        return list.Count switch { 0 => "", 1 => list[0], 2 => $"{list[0]} or {list[1]}", _ => string.Join(", ", list[..^1]) + " or " + list[^1] };
    }

    static string Describe(RuleConditions c)
    {
        // One file: "the program C:\x\y.exe when it is signed by ..."; otherwise "every program in ... and signed by ...".
        bool oneFile = c.Paths is [var only] && (!Glob.HasWildcards(only) || AnyAccountFile(only) != null) && c.Packages is not { Count: > 0 };
        var subject = c.Packages is { Count: > 0 } ? "the app package " + Or(c.Packages)
            : oneFile ? "the program " + (AnyAccountFile(c.Paths![0]) ?? c.Paths![0]) : "every program";
        var parts = new List<string>();
        if (c.Paths is { Count: > 0 } && !oneFile)
        {
            var where = c.Paths.Select(p => (FolderOf(p) ?? AnyAccountFolder(p)) is { } f ? $"in {f} (and its subfolders)"
                : AnyAccountFile(p) is { } file ? $"at {file}" : Glob.HasWildcards(p) ? $"whose path matches {p}" : $"at {p}");
            parts.Add(Or(where));
        }
        if (c.Names is { Count: > 0 }) parts.Add("named " + Or(c.Names));
        if (c.Signed == true) parts.Add("with a valid signature");
        if (c.Signed == false) parts.Add("without a signature Windows trusts");
        if (c.Signers is { Count: > 0 }) parts.Add("signed by " + Or(c.Signers.Select(Publisher)));
        if (c.Issuers is { Count: > 0 }) parts.Add("whose certificate " + Or(c.Issuers.Select(Publisher)) + " issued");
        if (c.AdminOnlyFolder == true) parts.Add("in a folder only administrators can change");
        if (c.AdminOnlyFolder == false) parts.Add("in a folder the child can change");
        var joined = parts.Count > 0 ? string.Join(", ", parts[..^1]) + (parts.Count > 1 ? " and " : "") + parts[^1] : "";
        var text = subject + (joined.Length == 0 ? "" : oneFile ? ", " + joined : " " + joined);
        if (c.Except is { HasAny: true } e)
        {
            var ex = Describe(e);
            text += ", except " + (ex.StartsWith("every program ") ? "programs " + ex["every program ".Length..] : ex);
        }
        return text;
    }
}

/// <summary>A problem the rule check found. Errors stop the rule from being saved; warnings need the parent's OK.</summary>
public sealed record RuleIssue(string Level, string Message)
{
    public const string Error = "error", Warning = "warning", Info = "info";
}

/// <summary>
/// Checks a rule before it is saved: values that can never match, conflicting conditions, and choices that cover more
/// than the parent probably means. What needs the PC's programs is checked on the server.
/// </summary>
public static class RuleCheck
{
    public const int MaxValues = 50, MaxValueLength = 1024;

    public static List<RuleIssue> Check(ProgramRule r)
    {
        var issues = new List<RuleIssue>();
        void E(string m) => issues.Add(new(RuleIssue.Error, m));
        void W(string m) => issues.Add(new(RuleIssue.Warning, m));
        if (r.Action == RuleAction.Unknown) E("Choose Allow or Block.");
        if (r.AllowChildren == true && r.Action == RuleAction.Block)
            E("\"And any program it starts\" is for allow rules: a blocked program is closed as it starts, so it starts nothing.");
        switch (r.Type)
        {
            case RuleType.Unknown: E("Choose what the rule matches on."); break;
            case RuleType.Conditions:
                if (r.Conditions is not { HasAny: true })
                {
                    E(r.Conditions is { HasUnknown: true } u ? $"Unknown condition: {string.Join(", ", u.Unknown!.Keys)}." : "Add at least one condition.");
                    break;
                }
                CheckConditions(r.Conditions, r.Action, issues, "");
                if (r.AllowsChildren) AdviseChildren(r.Conditions, W);
                break;
            default:
                var v = (r.Value ?? "").Trim();
                if (v.Length == 0) { E("Enter a value."); break; }
                CheckValue(r.Type, v, issues);
                var asConditions = r.Type switch
                {
                    RuleType.Path => new RuleConditions { Paths = [v] }, RuleType.Name => new RuleConditions { Names = [v] },
                    RuleType.Package => new RuleConditions { Packages = [v] }, RuleType.Signer => new RuleConditions { Signers = [v] },
                    _ => new RuleConditions { Issuers = [v] },
                };
                Advise(r.Action, asConditions, W);
                if (r.AllowsChildren) AdviseChildren(asConditions, W);
                break;
        }
        return issues;
    }

    /// <param name="label">"" for the rule's own conditions, else "Except: ".</param>
    static void CheckConditions(RuleConditions c, RuleAction action, List<RuleIssue> issues, string label)
    {
        void E(string m) => issues.Add(new(RuleIssue.Error, m));
        bool inner = label.Length > 0;
        foreach (var (type, list) in new[] { (RuleType.Path, c.Paths), (RuleType.Name, c.Names), (RuleType.Package, c.Packages), (RuleType.Signer, c.Signers), (RuleType.Issuer, c.Issuers) })
        {
            if (list is null) continue;
            if (list.Count > MaxValues) E($"{label}At most {MaxValues} values per condition.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in list)
            {
                var v = (raw ?? "").Trim();
                if (v.Length == 0) { E($"{label}An empty {KcJson.EnumName(type)} value: fill it in or remove it."); continue; }
                if (!seen.Add(v)) issues.Add(new(RuleIssue.Info, $"{label}{v} is listed twice; it is kept once."));
                foreach (var issue in ValueIssues(type, v)) issues.Add(issue with { Message = label + issue.Message });
            }
        }
        if (c.Signed == false && (c.Signers is { Count: > 0 } || c.Issuers is { Count: > 0 }))
            E($"{label}\"Not signed\" can't go with a signer or issuer: a program can't be both. Remove one of them.");
        if (c.AdminOnlyFolder is { } adminOnly && c.Paths is { Count: > 0 } paths)
        {
            // A path that is plainly in one kind of folder can never be in the other.
            if (paths.All(p => Fixed(p) && WinPath.IsAdminOnlyFolder(p) != adminOnly))
                E($"{label}None of the paths is in {(adminOnly ? "a folder only administrators can change" : "a folder the child can change")}, so this never matches.");
        }
        if (c.Except is { } ex)
        {
            if (inner) E($"{label}it can't have an exception of its own.");
            else if (!ex.HasAny) issues.Add(new(RuleIssue.Info, "The exception has no conditions, so it is left out."));
            else CheckConditions(ex, action, issues, "Except: ");
        }
        if (c.HasUnknown) E($"{label}Unknown condition: {string.Join(", ", c.Unknown!.Keys)}.");
        if (!inner) Advise(action, c, m => issues.Add(new(RuleIssue.Warning, m)));
    }

    /// <summary>No wildcard before the last '\'.</summary>
    static bool Fixed(string p) => WinPath.Directory(p) is { } d && !Glob.HasWildcards(d);

    static void CheckValue(RuleType type, string v, List<RuleIssue> issues) => issues.AddRange(ValueIssues(type, v));

    static IEnumerable<RuleIssue> ValueIssues(RuleType type, string v)
    {
        if (v.Length > MaxValueLength) { yield return new(RuleIssue.Error, $"A value can be at most {MaxValueLength} characters."); yield break; }
        bool hasSlash = v.IndexOfAny(['\\', '/']) >= 0;
        switch (type)
        {
            case RuleType.Name when hasSlash:
                yield return new(RuleIssue.Error, $"\"{v}\": a name is the program's file name only, like steam.exe. For a folder or full path, use a path.");
                break;
            case RuleType.Path:
                if (v.Trim('*', '?', '\\').Length == 0)
                    yield return new(RuleIssue.Error, $"\"{v}\" matches every program. Use the PC's setting for newly installed programs instead.");
                else if (!(v.Length >= 3 && (char.IsAsciiLetter(v[0]) || v[0] is '*' or '?') && v[1] == ':' && v[2] is '\\' or '/' || v.StartsWith(@"\\") || v.StartsWith('*')))
                    yield return new(RuleIssue.Error, $"\"{v}\" isn't a full path. Start with the drive, like C:\\Games\\steam.exe, or C:\\Games\\* for a whole folder.");
                else if (v[^1] is '\\' or '/')
                    yield return new(RuleIssue.Error, $"\"{v}\" is a folder: add * to match everything in it, like {v}*.");
                break;
            case RuleType.Package when hasSlash:
                yield return new(RuleIssue.Error, $"\"{v}\": a package is the app's package family name, like Microsoft.WindowsCalculator_8wekyb3d8bbwe.");
                break;
            case RuleType.Package when !v.Contains('_') && !Glob.HasWildcards(v):
                yield return new(RuleIssue.Warning, $"\"{v}\" doesn't look like a package family name (Name_PublisherId); it matches only a package called exactly that.");
                break;
            case RuleType.Signer or RuleType.Issuer:
                if (DnPattern.Parse(v) is { } fields && fields.Any(f => f.Pattern.Length == 0))
                    yield return new(RuleIssue.Error, $"\"{v}\" has an empty field: write it like O=Valve Corp. or just Valve Corp.");
                else if (v.Trim('*', '?').Length == 0)
                    yield return new(RuleIssue.Error, $"\"{v}\" matches every signed program.");
                break;
        }
    }

    /// <summary>Always a warning, and a stronger one when the child could make a matching program.</summary>
    static void AdviseChildren(RuleConditions c, Action<string> warn)
    {
        warn("And any program it starts: anything these programs start runs too, like a download opened from a browser or a game from a launcher.");
        bool hasPublisher = c.Signers is { Count: > 0 } || c.Issuers is { Count: > 0 } || c.Signed == true;
        bool adminOnly = c.AdminOnlyFolder == true || c.Paths is { Count: > 0 } paths && paths.All(WinPath.IsAdminOnlyFolder);
        if (!hasPublisher && !adminOnly)
            warn("A program the child copies or renames could match this rule and start anything. Adding a signer keeps it to that publisher's programs.");
    }

    /// <summary>Warnings only.</summary>
    static void Advise(RuleAction action, RuleConditions c, Action<string> warn)
    {
        bool allow = action == RuleAction.Allow;
        bool hasPublisher = c.Signers is { Count: > 0 } || c.Issuers is { Count: > 0 } || c.Signed == true;
        foreach (var p in c.Paths ?? [])
        {
            var folder = RuleText.FolderOf(p) ?? WinPath.Directory(p);
            if (RuleText.FolderOf(p) is { } f && AppFolders.IsBroad(f))
                warn($"{f} is a very broad folder: this covers a great many programs.");
            // A folder in any account's profile (C:\Users\*\...) is as fixed as one account's, and the child can change it.
            bool fixedFolder = folder != null && (!Glob.HasWildcards(folder) || WinPath.AnyAccountRest(folder + @"\") is { } rest && !Glob.HasWildcards(rest));
            if (allow && !hasPublisher && c.AdminOnlyFolder != true && fixedFolder && !WinPath.IsAdminOnlyFolder(p))
                warn($"The child can change {folder}\\: they could put any program there and it would be allowed. Adding a signer keeps it to that publisher's programs.");
            if (p.StartsWith('*') && allow && !hasPublisher)
                warn($"\"{p}\" matches in any folder, including ones the child can change.");
        }
        if (allow && c.Names is { Count: > 0 } && c.Paths is not { Count: > 0 } && !hasPublisher)
            warn("Any program renamed to " + string.Join(" or ", c.Names) + " would be allowed too.");
        if (allow && c.Signers?.Any(s => RuleText.Publisher(s).Contains("Microsoft", StringComparison.OrdinalIgnoreCase)) == true && !c.IsProgramLevel)
            warn("Microsoft also signs games (Minecraft, Solitaire, the Xbox app): this allows them too.");
        if (c.Issuers is { Count: > 0 } && !c.IsProgramLevel)
            warn("An issuer is usually a certificate authority that thousands of publishers use: this " + (allow ? "allows" : "blocks") + " all of their programs.");
        if (c.Signed == false && !c.IsProgramLevel && c.Signers is null)
            warn((allow ? "Allows" : "Blocks") + " every unsigned program, wherever it is.");
        if (allow && c.Signed == true && !c.IsProgramLevel && c.Signers is null && c.Issuers is null)
            warn("Allows every signed program from any publisher.");
        foreach (var n in c.Names ?? [])
            if (n.Trim('*', '?').Length == 0) warn($"The name \"{n}\" matches every program.");
    }
}
