using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Maho.Server;

/// <summary>Source-generated JSON serialization context for MahoServer IPC protocol and LSP transport.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CompilerServerRegistration))]
[JsonSerializable(typeof(CompilerServerRequest))]
[JsonSerializable(typeof(CompilerEmitOptions))]
[JsonSerializable(typeof(CompilerBackendOptions))]
[JsonSerializable(typeof(CompilerBackendMode))]
[JsonSerializable(typeof(CompilerBackendOutputKind))]
[JsonSerializable(typeof(CompilerServerResponse))]
[JsonSerializable(typeof(CompilerServerControlRequest))]
[JsonSerializable(typeof(CompilerServerControlResponse))]
[JsonSerializable(typeof(CompilerToolingRequest))]
[JsonSerializable(typeof(CompilerToolingResponse))]
[JsonSerializable(typeof(CompilerWatchRequest))]
[JsonSerializable(typeof(CompilerWatchEvent))]
[JsonSerializable(typeof(CompilerServerFileResult))]
[JsonSerializable(typeof(CompilerServerFileResult[]))]
[JsonSerializable(typeof(CompilerStageTiming))]
[JsonSerializable(typeof(CompilerStageTiming[]))]
[JsonSerializable(typeof(CompilerProfileReport))]
[JsonSerializable(typeof(CompilerProjectContext))]
[JsonSerializable(typeof(CompilerOptions))]
[JsonSerializable(typeof(CompilerModuleReference))]
[JsonSerializable(typeof(CompilerModuleReference[]))]
[JsonSerializable(typeof(CompilerModuleInput))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
public partial class MahoServerJsonContext : JsonSerializerContext
{
}

/// <summary>Indented source-generated JSON serialization context for <see cref="CompilerManifest"/> files.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(CompilerManifest))]
internal partial class MahoServerManifestJsonContext : JsonSerializerContext
{
}

/// <summary>Compact source-generated JSON serialization context ignoring null properties for LSP framing.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonElement))]
internal partial class LspJsonContext : JsonSerializerContext
{
}

