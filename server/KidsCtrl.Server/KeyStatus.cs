using System.Text.Json.Serialization;
using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// How a feature that needs another service's key stands (AI with OpenRouter, categories with Cloudflare): on, off (the
/// parent's AI switch), noKey, or refused (with the reason and when). A refused key stays refused until a parent saves a
/// key that the service accepts.
/// </summary>
public sealed record KeyStatus(string State, string? Why = null, DateTimeOffset? At = null)
{
    public const string On = "on", Off = "off", NoKey = "noKey", Refused = "refused";

    [JsonIgnore] public bool IsOn => State == On;

    public static KeyStatus? Refusal(Store store, string name, Tx? tx = null) =>
        store.GetSetting(name, tx) is { } json ? KcJson.Deserialize<KeyStatus>(json) : null;

    /// <summary>False when one is kept already: the first one counts.</summary>
    public static bool Refuse(Store store, string name, string why, DateTimeOffset at)
    {
        if (store.GetSetting(name) != null) return false;
        store.SetSetting(name, KcJson.Serialize(new KeyStatus(Refused, why, at)));
        return true;
    }
}
