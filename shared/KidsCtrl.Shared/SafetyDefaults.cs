namespace KidsCtrl.Shared;

/// <summary>
/// "Block non-Firefox browsers": one block rule (<see cref="RuleSource.Safety"/>) per browser except Firefox, which
/// KidsCtrl manages with its extension. A PC applies them only while Firefox is installed, so a child always has a
/// browser. A parent's own rule on a browser beats them.
///
/// The rules use program paths, never a publisher, so a family can block Chrome and keep Google Drive. Path rules are
/// program-level, so they win over the first scan's rules and the built-in allow list. Edge's WebView2 and EdgeCore,
/// which Windows and many apps need, are not matched.
/// </summary>
public static class SafetyDefaults
{
    /// <summary>Raised when the list changes, so that servers add the new defaults to PCs paired before.</summary>
    public const int Version = 1;

    public sealed record Browser(string Id, string Name, string[] Paths);

    const string Pf = @"C:\Program Files*\";               // Program Files and Program Files (x86)
    const string Local = @"C:\Users\*\AppData\Local\";     // per-user installs, every account
    const string Apps = @"C:\Program Files\WindowsApps\";  // Store apps

    public static readonly Browser[] Browsers =
    [
        new("chrome", "Google Chrome", [Pf + @"Google\Chrome*\Application\chrome.exe", Local + @"Google\Chrome*\Application\chrome.exe"]),
        new("edge", "Microsoft Edge (the browser; WebView2 stays allowed)",
            [Pf + @"Microsoft\Edge\Application\msedge.exe", Pf + @"Microsoft\Edge Beta\Application\msedge.exe",
             Pf + @"Microsoft\Edge Dev\Application\msedge.exe", Local + @"Microsoft\Edge SxS\Application\msedge.exe"]),
        new("brave", "Brave", [Pf + @"BraveSoftware\Brave-Browser*\Application\brave.exe", Local + @"BraveSoftware\Brave-Browser*\Application\brave.exe"]),
        new("opera", "Opera", [Pf + @"Opera\launcher.exe", Pf + @"Opera\*opera.exe", Local + @"Programs\Opera\launcher.exe", Local + @"Programs\Opera\*opera.exe"]),
        new("operaGx", "Opera GX", [Pf + @"Opera GX\launcher.exe", Pf + @"Opera GX\*opera.exe", Local + @"Programs\Opera GX\launcher.exe", Local + @"Programs\Opera GX\*opera.exe"]),
        new("vivaldi", "Vivaldi", [Pf + @"Vivaldi\Application\vivaldi.exe", Local + @"Vivaldi\Application\vivaldi.exe"]),
        // Tor Browser unpacks wherever the user chooses, and its browser is a firefox.exe.
        new("tor", "Tor Browser", [@"*\Tor Browser\Browser\firefox.exe"]),
        new("duckduckgo", "DuckDuckGo", [Apps + @"DuckDuckGo.DesktopBrowser_*\DuckDuckGo.exe"]),
        new("yandex", "Yandex Browser", [Local + @"Yandex\YandexBrowser\Application\browser.exe", Pf + @"Yandex\YandexBrowser\Application\browser.exe"]),
        new("arc", "Arc", [Apps + @"TheBrowserCompany.Arc_*\Arc.exe"]),
        new("chromium", "Chromium", [Pf + @"Chromium\Application\chrome.exe", Local + @"Chromium\Application\chrome.exe"]),
        new("waterfox", "Waterfox", [Pf + @"Waterfox*\waterfox.exe", Local + @"Waterfox*\waterfox.exe"]),
        new("librewolf", "LibreWolf", [Pf + @"LibreWolf\librewolf.exe", Local + @"Programs\LibreWolf\librewolf.exe"]),
        new("floorp", "Floorp", [Pf + @"Ablaze Floorp\floorp.exe", Local + @"Programs\Ablaze Floorp\floorp.exe"]),
        new("zen", "Zen Browser", [Pf + @"Zen Browser\zen.exe", Local + @"Programs\Zen Browser\zen.exe"]),
    ];

    /// <summary>One block rule per browser, matching any of its install paths.</summary>
    public static List<ProgramRule> Rules() => Browsers.Select(b => new ProgramRule
    {
        Action = RuleAction.Block,
        Type = RuleType.Conditions,
        Conditions = new RuleConditions { Paths = b.Paths.ToList() },
        Source = RuleSource.Safety,
        Description = b.Name,
    }).ToList();

    /// <summary>
    /// The allow rule for a Firefox that KidsCtrl installs. The first scan can run before Firefox is there, and new
    /// programs are blocked by default.
    /// </summary>
    public static ProgramRule FirefoxRule() => new()
    {
        Action = RuleAction.Allow,
        Type = RuleType.Conditions,
        Conditions = new RuleConditions { Paths = [@"C:\Program Files\Mozilla Firefox\*"], Signers = ["O=Mozilla Corporation"] },
        Source = RuleSource.Parent,
        Description = "Firefox, installed by KidsCtrl",
    };

    /// <summary>Edge's browser on a default install, to find out whether the policy blocks it (see BrowserPolicies).</summary>
    public const string EdgeBrowserPath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";

    /// <summary>
    /// The policy closes Edge's browser for the children. The agent then turns off Edge's startup boost and background
    /// mode, which would start a hidden Edge at every sign-in only for the guard to close it.
    /// </summary>
    public static bool BlocksEdge(Policy policy)
    {
        var p = policy.Programs;
        if (policy.Mode != PolicyMode.Enforce || !p.AppliesToAllUsers && p.Users.Count == 0) return false;
        var matcher = new ProgramMatcher(new ProgramSettings { AllUsers = true, DefaultAction = p.DefaultAction, Rules = p.Rules, Utilities = p.Utilities });
        var edge = new FileFacts
        {
            SignatureStatus = "Valid", SignatureKind = "Embedded", OriginalFileName = "msedge.exe",
            Signer = CertName.FromDn("CN=Microsoft Corporation, O=Microsoft Corporation"),
            Issuer = CertName.FromDn("CN=Microsoft Code Signing PCA 2011, O=Microsoft Corporation"),
        };
        return matcher.Evaluate(new ProgramFacts { ImagePath = EdgeBrowserPath, UserSid = PolicyDefaults.ChildPlaceholderSid }, () => edge).Block;
    }
}
