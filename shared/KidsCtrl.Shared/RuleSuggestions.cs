using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace KidsCtrl.Shared;

/// <summary>A rule that would cover one program, with what it would also cover.</summary>
public sealed record RuleSuggestion(RuleType Type, string Value, string Label)
{
    /// <summary>Why allowing by this rule can cover more than intended, if it can.</summary>
    public string? AllowWarning { get; init; }
    /// <summary>Why blocking by this rule can miss or over-block, if it can.</summary>
    public string? BlockWarning { get; init; }
    /// <summary>Offered first to the parent.</summary>
    public bool Recommended { get; init; }
}

/// <summary>
/// Candidate rules for a program: by exact path, name, package, verified signer and verified issuer. Used by the agent's
/// audit output and by the parent page.
/// </summary>
public static class RuleSuggestions
{
    public const string WindowsIssuerCn = "Microsoft Windows Production PCA 2011";

    public static List<RuleSuggestion> For(ProgramFacts p, FileFacts f)
    {
        var list = new List<RuleSuggestion>();
        var path = p.ImagePath;
        if (path is null) return list;
        var name = WinPath.FileName(path);
        bool adminOnly = WinPath.IsAdminOnlyFolder(path);

        list.Add(new RuleSuggestion(RuleType.Path, path, $"Only this file ({path})")
        {
            AllowWarning = adminOnly ? null : "Not in Program Files or Windows: the child may be able to replace this file with another program.",
            BlockWarning = "A copy of the file somewhere else would not be blocked.",
        });

        if (p.PackageFamilyName is string pfn)
            list.Add(new RuleSuggestion(RuleType.Package, pfn, $"The app package {pfn}"));

        list.Add(new RuleSuggestion(RuleType.Name, name, $"Any program named {name}")
        {
            AllowWarning = $"Any other program renamed to {name} would be allowed too.",
        });

        if (f.IsSigned && f.Signer?.RuleValue() is string signer)
        {
            var publisher = f.Signer.DisplayName;
            bool microsoft = f.Signer.Values("O").Any(o => o.Equals("Microsoft Corporation", StringComparison.OrdinalIgnoreCase));
            list.Add(new RuleSuggestion(RuleType.Signer, signer, $"Everything signed by {publisher}")
            {
                AllowWarning = microsoft
                    ? "Also allows every other Microsoft program, including games like Minecraft and Solitaire."
                    : $"Also allows every other program from {publisher}, including ones installed later.",
                BlockWarning = $"Also blocks every other program from {publisher}{(publisher.EndsWith('.') ? "" : ".")}",
            });
            if (f.Issuer?.RuleValue() is string issuer)
            {
                var issuerName = f.Issuer.Get("CN") ?? f.Issuer.DisplayName;
                bool windows = IsWindowsIssuer(f.Issuer);
                bool publicCa = IsPublicCa(f.Issuer, f.Signer);
                list.Add(new RuleSuggestion(RuleType.Issuer, issuer,
                    windows ? "Every program that is part of Windows" : $"Everything whose certificate {issuerName} issued")
                {
                    AllowWarning = windows ? "Allows all of Windows' own programs." :
                        publicCa ? $"{issuerName} is a public certificate authority that thousands of publishers use: all of their programs would be allowed." : null,
                    BlockWarning = windows ? "Blocks most of Windows' own programs, including Settings, Task Manager and the terminals (only the shell and sign-in stay protected)." :
                        publicCa ? $"{issuerName} is a public certificate authority: programs from thousands of publishers would be blocked." : null,
                });
            }
        }

        // Packages keep their identity across updates (their folder changes with each version), a path in Program Files
        // is stable and admin-only, and otherwise the publisher is the safest choice.
        var recommended =
            list.FirstOrDefault(s => s.Type == RuleType.Package) ??
            (adminOnly ? list.First(s => s.Type == RuleType.Path) : null) ??
            list.FirstOrDefault(s => s.Type == RuleType.Signer) ??
            list.First(s => s.Type == RuleType.Path);
        return list.Select(s => s == recommended ? s with { Recommended = true } : s).ToList();
    }

    /// <summary>Why no signer or issuer rule is possible, or null if they are.</summary>
    public static string? WhyNoPublisherRule(FileFacts f) =>
        f.IsSigned ? null
        : f.SignatureStatus == "NotSigned" ? "the file is not signed"
        : $"the signature is {f.SignatureStatus} (not trusted by Windows)";

    public static bool IsWindowsIssuer(CertName issuer) =>
        (issuer.Get("CN") ?? "").StartsWith("Microsoft Windows Production PCA", StringComparison.OrdinalIgnoreCase) &&
        issuer.Values("O").Any(o => o.Equals("Microsoft Corporation", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// An issuer from a different organization than the signer is a public certificate authority (DigiCert, Sectigo...),
    /// shared by many unrelated publishers.
    /// </summary>
    public static bool IsPublicCa(CertName issuer, CertName? signer)
    {
        var io = issuer.Get("O");
        var so = signer?.Get("O");
        if (io is null || so is null) return true;
        return !io.Equals(so, StringComparison.OrdinalIgnoreCase);
    }

    static readonly JsonTypeInfo<string> PrintString = (JsonTypeInfo<string>)new JsonSerializerOptions
        { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = KcJsonContext.Default }.GetTypeInfo(typeof(string));

    /// <summary>One line of rules.json, for example { "action": "allow", "type": "path",   "value": "C:\\..." },</summary>
    public static string ToJsonLine(RuleType type, string value, RuleAction action)
    {
        var t = KcJson.EnumName(type);
        return $"{{ \"action\": \"{KcJson.EnumName(action)}\", \"type\": {JsonSerializer.Serialize(t, PrintString)}," +
               $"{new string(' ', Math.Max(1, 7 - t.Length))}\"value\": {JsonSerializer.Serialize(value, PrintString)} }},";
    }
}

/// <summary>
/// One choice in the Allow… / Block… dialog. <paramref name="Kind"/>: folder (install folder and subfolders), program
/// (only this file) or package (a Store app).
/// </summary>
public sealed record RuleChoice(string Kind, string Label, ProgramRule Rule, bool Recommended, string? Warning);

/// <summary>
/// The Allow… / Block… dialog's choices for a program:
///   allow: (1) everything its publisher signed in its install folder, (2) only this file, signed by its publisher.
///          Unsigned programs: the folder when only administrators can change it, else the file.
///   block: (1) everything in its install folder, (2) only this file.
/// A Store app gets its package instead of the folder. When the parent process is known, allowing also offers that
/// program and anything it starts, which is recommended for a program in a Temp folder (an installer's copy of itself).
/// </summary>
public static class RuleChoices
{
    /// <param name="anyAccount">
    /// Synced settings: a program in one account's profile gets rules for that place in any account's profile
    /// (<see cref="WinPath.AnyAccount"/>), so that they hold on a PC where the account has another name.
    /// </param>
    /// <param name="startedBy">The parent process, when known.</param>
    public static List<RuleChoice> For(InventoryItem item, RuleAction action, bool anyAccount = false, InventoryItem? startedBy = null)
    {
        var list = new List<RuleChoice>();
        var path = WinPath.Normalize(item.Path);
        if (anyAccount) path = WinPath.AnyAccount(path);
        // A place in words: the folder "C:\Games\", or any account's AppData\Local\Discord\.
        static string Folder(string folder) => RuleText.AnyAccountFolder(folder + "*") ?? $"the folder \"{folder}\"";
        static string File(string file) => RuleText.AnyAccountFile(file) ?? file;
        var facts = item.ToFileFacts();
        var signer = facts.IsSigned ? facts.Signer?.RuleValue() : null;
        var publisher = facts.Signer?.DisplayName;
        var app = AppFolders.Of(path, item.PackageFamilyName, item.DisplayName);
        bool allow = action == RuleAction.Allow;
        var verb = allow ? "Allow" : "Block";
        string Note(string what) => $"{verb} {what} ({item.Title})";

        if (app.PackageFamilyName is { } pfn)
            list.Add(new RuleChoice("package", $"The app {app.Name} (package {pfn}), whatever version",
                new ProgramRule { Action = action, Type = RuleType.Package, Value = pfn, Description = Note("the app package") }, false, null));

        if (app.RuleFolder && app.PackageFamilyName is null)
        {
            var folderGlob = app.Folder + "*";
            bool adminOnly = WinPath.IsAdminOnlyFolder(app.Folder);
            if (!allow)
                list.Add(new RuleChoice("folder", $"Everything in {Folder(app.Folder)} and subfolders, whoever signed it",
                    new ProgramRule { Action = action, Type = RuleType.Path, Value = folderGlob, Description = Note($"everything in {app.Folder}") }, false, null));
            else if (signer != null)
                list.Add(new RuleChoice("folder", $"Everything signed by {publisher} in {Folder(app.Folder)} and subfolders",
                    new ProgramRule
                    {
                        Action = action, Type = RuleType.Conditions, Conditions = new RuleConditions { Paths = [folderGlob], Signers = [signer] },
                        Description = Note($"everything {publisher} signed in {app.Folder}"),
                    }, false, null));
            else
                list.Add(new RuleChoice("folder", $"Everything in {Folder(app.Folder)} and subfolders (not signed)",
                    new ProgramRule { Action = action, Type = RuleType.Path, Value = folderGlob, Description = Note($"everything in {app.Folder}") }, false,
                    adminOnly ? "Not signed: any program an administrator puts in this folder is allowed."
                              : "Not signed, and the child can change this folder: they could put any program there and it would be allowed."));
        }

        if (app.PackageFamilyName is null)
        {
            if (allow && signer != null)
                list.Add(new RuleChoice("program", $"Only this program ({File(path)}), signed by {publisher}",
                    new ProgramRule
                    {
                        Action = action, Type = RuleType.Conditions, Conditions = new RuleConditions { Paths = [path], Signers = [signer] },
                        Description = Note("only this program"),
                    }, false, null));
            else
                list.Add(new RuleChoice("program", $"Only this program ({File(path)})",
                    new ProgramRule { Action = action, Type = RuleType.Path, Value = path, Description = Note("only this program") }, false,
                    allow ? (WinPath.IsAdminOnlyFolder(path) ? null : "Not signed, and the child can change this folder: they could replace this file with another program.")
                          : "A copy of it somewhere else wouldn't be blocked."));
        }

        if (allow && startedBy is { Path.Length: > 0 } parent)
        {
            // The parent process: by its publisher and name when signed (a copy anywhere is the same program), else by path.
            var pf = parent.ToFileFacts();
            var parentPath = anyAccount ? WinPath.AnyAccount(WinPath.Normalize(parent.Path)) : WinPath.Normalize(parent.Path);
            var parentName = pf.OriginalFileName ?? parent.FileName;
            var by = pf.IsSigned && pf.Signer?.RuleValue() is { } parentSigner
                ? new RuleConditions { Names = [parentName], Signers = [parentSigner] }
                : new RuleConditions { Paths = [parentPath] };
            var who = by.Signers != null ? $"{parentName} (signed by {pf.Signer!.DisplayName})" : File(parentPath);
            string? warning = by.Signers != null ? null : WinPath.IsAdminOnlyFolder(parent.Path)
                ? "Not signed: any program an administrator puts there starts what it likes."
                : "Not signed, and the child can change its folder: they could put a program there that starts anything.";
            list.Add(new RuleChoice("starter", $"{who} and any program it starts",
                Simplify(new ProgramRule
                {
                    Action = action, Type = RuleType.Conditions, Conditions = by, AllowChildren = true,
                    Description = $"Allow {parentName} and what it starts ({item.Title})",
                }), false, warning));
        }

        // Recommended: the package; else the parent process for a program in a Temp folder; else the folder, unless it
        // allows an unsigned program in a folder the child can change; else only this program.
        var recommended =
            list.FirstOrDefault(c => c.Kind == "package") ??
            (InTemp(item.Path) ? list.FirstOrDefault(c => c.Kind == "starter" && c.Warning == null) : null) ??
            list.FirstOrDefault(c => c.Kind == "folder" && !(allow && c.Warning != null && !WinPath.IsAdminOnlyFolder(app.Folder))) ??
            list.FirstOrDefault(c => c.Kind == "program") ?? list.FirstOrDefault();
        return list.Select(c => c == recommended ? c with { Recommended = true } : c)
                   .OrderByDescending(c => c.Recommended).ToList();
    }

    /// <summary>In Windows' or an account's Temp folder.</summary>
    static bool InTemp(string path) => WinPath.IsUnder(path, @"C:\Windows\Temp") ||
        WinPath.AnyAccountRest(WinPath.AnyAccount(path)) is { } rest && rest.StartsWith(@"AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase);

    /// <summary>A conditions rule with one value of one kind becomes a plain rule of that type.</summary>
    public static ProgramRule Simplify(ProgramRule r)
    {
        if (r.Type != RuleType.Conditions || r.Conditions is null) return r;
        var c = r.Conditions.Clean();
        if (c.Signed != null || c.AdminOnlyFolder != null || c.Except != null || c.HasUnknown) { r.Conditions = c; r.Value = ""; return r; }
        var lists = new (RuleType Type, List<string>? Values)[] { (RuleType.Path, c.Paths), (RuleType.Name, c.Names), (RuleType.Package, c.Packages), (RuleType.Signer, c.Signers), (RuleType.Issuer, c.Issuers) }
            .Where(x => x.Values is { Count: > 0 }).ToList();
        if (lists.Count == 1 && lists[0].Values!.Count == 1)
        {
            r.Type = lists[0].Type;
            r.Value = lists[0].Values![0];
            r.Conditions = null;
        }
        else { r.Conditions = c; r.Value = ""; }
        return r;
    }
}
