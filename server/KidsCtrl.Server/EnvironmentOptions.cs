namespace KidsCtrl.Server;

/// <summary>
/// Every option can come from an environment variable: KIDSCTRL_ and the option in capitals (--code-lab is
/// KIDSCTRL_CODE_LAB). A non-empty variable wins over the command line. KIDSCTRL_PROXY takes a comma- or space-separated list.
/// </summary>
public static class EnvironmentOptions
{
    public static readonly string[] Names = ["data", "port", "cert", "key", "downloads", "proxy", "log", "code-lab", "use-hash-to-enrich-pgrm-data", "diag-api-key", "zoho-api-key", "public-url"];

    public static string Variable(string option) => "KIDSCTRL_" + option.ToUpperInvariant().Replace('-', '_');

    /// <summary>Each option the environment sets is moved to the end with the environment's value, as if typed there.</summary>
    public static string[] Apply(string[] args, Func<string, string?> env)
    {
        var fromEnv = Names.Select(n => (n, value: env(Variable(n)))).Where(e => !string.IsNullOrWhiteSpace(e.value)).ToList();
        var result = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (fromEnv.Any(e => args[i] == "--" + e.n)) { i++; continue; }
            result.Add(args[i]);
        }
        foreach (var (n, value) in fromEnv)
            foreach (var v in n == "proxy" ? value!.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries) : [value!.Trim()])
                result.AddRange(["--" + n, v]);
        return result.ToArray();
    }
}
