using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace KidsCtrl.Shared;

/// <summary>
/// JSON settings for every KidsCtrl document: camelCase names and enums, and unknown fields ignored, so that an older
/// reader accepts documents from a newer writer. Types are described by source-generated contexts (<see cref="KcJsonContext"/>,
/// and a program's own through <see cref="AddResolver"/>), because Native AOT (the Linux server) cannot inspect types at
/// run time. Programs that allow reflection (the Windows client) fall back to it for anything else; the server does not.
/// </summary>
public static class KcJson
{
    static readonly List<IJsonTypeInfoResolver> Added = [];
    static readonly IJsonTypeInfoResolver Contexts = new ContextChain();
    public static readonly JsonSerializerOptions Options = Create(indented: false);
    public static readonly JsonSerializerOptions Indented = Create(indented: true);

    /// <summary>
    /// Without reflection: the server (JsonSerializerIsReflectionEnabledByDefault false, and always under Native AOT), and
    /// the tests (the KidsCtrl.StrictJson switch), so that a type missing from the contexts fails there and not in production.
    /// </summary>
    public static bool Strict { get; } = !JsonSerializer.IsReflectionEnabledByDefault ||
                                         AppContext.TryGetSwitch("KidsCtrl.StrictJson", out var strict) && strict;

    /// <summary>A program's own source-generated types (the server's). Call before its first JSON.</summary>
    public static void AddResolver(IJsonTypeInfoResolver resolver)
    {
        lock (Added)
            if (!Added.Contains(resolver)) Added.Add(resolver);
    }

    static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions { WriteIndented = indented };
        Configure(o);
        o.MakeReadOnly();
        return o;
    }

    /// <summary>For options owned by someone else, for example ASP.NET Core's.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Reflection is used only where the program allows it (Strict is false).")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Reflection is used only where the program allows it (Strict is false).")]
    public static void Configure(JsonSerializerOptions o)
    {
        o.PropertyNameCaseInsensitive = true;
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.DictionaryKeyPolicy = null;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        // Hand-edited files (rules.json) may use comments and trailing commas.
        o.ReadCommentHandling = JsonCommentHandling.Skip;
        o.AllowTrailingCommas = true;
        // Values an older agent does not know become Unknown instead of failing the whole document.
        o.Converters.Add(new LenientEnumConverter<RuleType>(RuleType.Unknown));
        o.Converters.Add(new LenientEnumConverter<RuleAction>(RuleAction.Unknown));
        o.Converters.Add(new LenientEnumConverter<PolicyMode>(PolicyMode.Enforce));
        o.Converters.Add(new LenientEnumConverter<RuleSource>(RuleSource.Parent));
        o.Converters.Add(new LenientEnumConverter<LocalRequestState>(LocalRequestState.Waiting));
        // Other enums carry [JsonConverter(typeof(CamelEnum<T>))]. With reflection, enums of other assemblies get the same.
        if (!Strict) o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        o.TypeInfoResolverChain.Clear();
        o.TypeInfoResolverChain.Add(Contexts);
        if (!Strict) o.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
    }

    /// <summary>How <typeparamref name="T"/> is written and read with <see cref="Options"/>.</summary>
    public static JsonTypeInfo<T> Info<T>(bool indented = false) => (JsonTypeInfo<T>)(indented ? Indented : Options).GetTypeInfo(typeof(T));

    public static string Serialize<T>(T value, bool indented = false) => JsonSerializer.Serialize(value, Info<T>(indented));

    public static byte[] SerializeToUtf8Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Info<T>());

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize(json, Info<T>());

    public static string EnumName<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    /// <summary>Shared's context, then the program's.</summary>
    sealed class ContextChain : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            if (((IJsonTypeInfoResolver)KcJsonContext.Default).GetTypeInfo(type, options) is { } info) return info;
            lock (Added)
                foreach (var resolver in Added)
                    if (resolver.GetTypeInfo(type, options) is { } found) return found;
            return null;
        }
    }
}

/// <summary>An enum as its camelCase name, like JsonStringEnumConverter(CamelCase); one per enum, which Native AOT needs.</summary>
public sealed class CamelEnum<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase) where T : struct, Enum;

/// <summary>The types Shared and every program write and read. Filled from what the tests and the parent page use.</summary>
[JsonSerializable(typeof(global::KidsCtrl.Shared.AgentEvent))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.AgentStatus))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.AiRedirect))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.AiSite))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.BlockNotice))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.BrowserInfo))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.BuiltInAllow))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.BuiltInRules))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.BuiltInUtility))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.BuiltInWebsite))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.CategoryFilter))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.CertName))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ChatLinkRequest))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ChatLinkResponse))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ClientUpdate))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.DecisionLevel))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.DeviceUser))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.DowntimeGrant))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.DowntimeNotice))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.DowntimeSettings))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.DowntimeState))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.EnrollProofRequest))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.EnrollProofResponse))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.EnrollRequest))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.EnrollResponse))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.EventBatch))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.EventBatchResult))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ExtensionConfig))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ExtensionLimit))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ExtraTime))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.FamilySettings))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.FamilyStatus))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.InstallAccepted))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.InstallReport))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.InventoryItem))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.InventoryReport))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LimitApp))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LimitAsk))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LimitCategory))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LimitSettings))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LimitState))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LocalRequestState))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LogBatch))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LogEntry))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.LogSettings))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.OsInfo))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.PcTurnOff))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.Policy))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.PolicyMode))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ProgramRule))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ProgramSettings))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ProgramTimeRow))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RequestState))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RequestStatus))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RequestUpdate))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RevisionChange))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RuleAction))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RuleConditions))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RuleIssue))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RuleSource))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RuleSuggestion))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.RuleType))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ScreenTimeRow))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.SearchRow))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.SetupInfo))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.SignedPolicy))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.SiteCategoryInfo))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.SiteInfo))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.SiteTimeRow))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.TrayMessage))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.TraySession))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.TrayStatus))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.TurnedOff))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.UnblockRequest))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.UnlockAsk))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.UnsupportedRule))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.UsageReport))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.UsageSample))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.UsageWindow))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.UserPolicyValue))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.VersionInfo))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.VideoTimeRow))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WebActivity))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WebActivitySearch))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WebActivitySite))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WebActivityVideo))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WebCategory))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WebCategoryCatalog))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WebSettings))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.WsMessage))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.YouTubeAsk))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.YouTubeAskState))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.YouTubeSettings))]
[JsonSerializable(typeof(global::KidsCtrl.Shared.ZoneInfo))]
[JsonSerializable(typeof(global::System.Boolean))]
[JsonSerializable(typeof(global::System.Char))]
[JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<System.String, System.Boolean>))]
[JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<System.String, System.Collections.Generic.List<System.String>>))]
[JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<System.String, System.Int32>))]
[JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<System.String, System.String[]>))]
[JsonSerializable(typeof(global::System.Collections.Generic.Dictionary<System.String, System.Text.Json.JsonElement>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.AgentEvent>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.AiSite>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.BlockNotice>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.BrowserInfo>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.BuiltInAllow>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.BuiltInUtility>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.BuiltInWebsite>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.DeviceUser>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.ExtensionLimit>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.ExtraTime>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.InventoryItem>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.LimitApp>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.LimitCategory>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.LimitState>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.LogEntry>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.ProgramRule>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.ProgramTimeRow>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.RuleIssue>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.RuleSuggestion>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.ScreenTimeRow>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.SearchRow>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.SiteCategoryInfo>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.SiteTimeRow>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.TraySession>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.UnsupportedRule>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.UsageWindow>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.VideoTimeRow>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.WebActivitySearch>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.WebActivitySite>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.WebActivityVideo>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.WebCategory>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<KidsCtrl.Shared.YouTubeAskState>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<System.Int32>))]
[JsonSerializable(typeof(global::System.Collections.Generic.List<System.String>))]
[JsonSerializable(typeof(global::System.DateTimeOffset))]
[JsonSerializable(typeof(global::System.Double))]
[JsonSerializable(typeof(global::System.Int32))]
[JsonSerializable(typeof(global::System.Int64))]
[JsonSerializable(typeof(global::System.Int64[]))]
[JsonSerializable(typeof(global::System.Nullable<KidsCtrl.Shared.LocalRequestState>))]
[JsonSerializable(typeof(global::System.Nullable<KidsCtrl.Shared.PolicyMode>))]
[JsonSerializable(typeof(global::System.Nullable<KidsCtrl.Shared.RequestStatus>))]
[JsonSerializable(typeof(global::System.Nullable<KidsCtrl.Shared.RuleAction>))]
[JsonSerializable(typeof(global::System.Nullable<KidsCtrl.Shared.RuleSource>))]
[JsonSerializable(typeof(global::System.Nullable<System.Boolean>))]
[JsonSerializable(typeof(global::System.Nullable<System.DateTimeOffset>))]
[JsonSerializable(typeof(global::System.Nullable<System.Double>))]
[JsonSerializable(typeof(global::System.Nullable<System.Int64>))]
[JsonSerializable(typeof(global::System.Object))]
[JsonSerializable(typeof(global::System.Object[]))]
[JsonSerializable(typeof(global::System.String[]))]
[JsonSerializable(typeof(global::System.Text.Json.JsonElement))]
[JsonSerializable(typeof(global::System.Text.Json.Nodes.JsonObject))]
[JsonSerializable(typeof(global::System.UInt32))]
internal sealed partial class KcJsonContext : JsonSerializerContext;

/// <summary>Times as text in both databases: ISO 8601 round-trip in UTC, so that text order is time order.</summary>
public static class Timestamps
{
    public static string ToText(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static DateTimeOffset Parse(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static DateTimeOffset? TryParse(string? s) =>
        s != null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;
}

/// <summary>Reads an enum from its name (any case, '-' and '_' ignored); anything unrecognized becomes the fallback.</summary>
public sealed class LenientEnumConverter<T>(T fallback) : JsonConverter<T> where T : struct, Enum
{
    static readonly Dictionary<string, T> ByName = Enum.GetValues<T>().ToDictionary(v => Normalize(v.ToString()), v => v);

    static string Normalize(string s) => s.Replace("-", "").Replace("_", "").Trim().ToLowerInvariant();

    public static T Parse(string? s, T fallback) =>
        s != null && ByName.TryGetValue(Normalize(s), out var v) ? v : fallback;

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return Parse(reader.GetString(), fallback);
            case JsonTokenType.Number when reader.TryGetInt32(out var n) && Enum.IsDefined(typeof(T), n):
                return (T)Enum.ToObject(typeof(T), n);
            case JsonTokenType.StartObject or JsonTokenType.StartArray:
                reader.Skip();
                return fallback;
            default:
                return fallback;
        }
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(KcJson.EnumName(value));
}
