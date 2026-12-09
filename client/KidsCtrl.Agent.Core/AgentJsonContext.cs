using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent.Core;

/// <summary>The agent core's own JSON types, source-generated like Shared's and the server's (see KcJson).</summary>
[JsonSerializable(typeof(global::KidsCtrl.Agent.Core.AgentEngine.TrayOff))]
[JsonSerializable(typeof(global::KidsCtrl.Agent.Core.LocalInstall))]
[JsonSerializable(typeof(global::KidsCtrl.Agent.Core.LocalRequest))]
[JsonSerializable(typeof(global::KidsCtrl.Agent.Core.Registration))]
[JsonSerializable(typeof(global::KidsCtrl.Agent.Core.ServerLink.ProblemBody))]
[JsonSerializable(typeof(global::KidsCtrl.Agent.Core.ServiceRun))]
internal sealed partial class AgentJsonContext : JsonSerializerContext
{
    // CA2255 warns about module initializers in libraries; here it is the point: the types register before any use.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => KcJson.AddResolver(Default);
}
