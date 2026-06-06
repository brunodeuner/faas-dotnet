using System.Text.Json;
using System.Text.Json.Serialization;

// Source-generated JSON context para serialização AOT-safe.
// Tem que viver num arquivo separado — source generators não rodam em arquivos
// que usam top-level statements.
[JsonSerializable(typeof(ExecuteRequest))]
[JsonSerializable(typeof(ExecuteResponse))]
[JsonSerializable(typeof(CostInfo))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class AppJsonContext : JsonSerializerContext { }
