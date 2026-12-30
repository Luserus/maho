using System.Text.Json;
using System.Text.Json.Serialization;
using Miryo.Protocol;

namespace Miryo.Toolchain;

/// <summary>Source-generated JSON context for Miryo manifest files (indented).</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ToolchainRootManifest))]
[JsonSerializable(typeof(BinManifest))]
[JsonSerializable(typeof(ToolManifest))]
[JsonSerializable(typeof(CompilerManifest))]
[JsonSerializable(typeof(EishoRootManifest))]
internal partial class MiryoManifestJsonContext : JsonSerializerContext
{
}

/// <summary>Source-generated JSON context for Miryo toolchain index, repository metadata, and server-manager wire DTOs.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true)]
[JsonSerializable(typeof(ToolchainRepositoryIndex))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(CompilerServerFileResult[]))]
[JsonSerializable(typeof(CompilerStageTiming))]
[JsonSerializable(typeof(CompilerStageTiming[]))]
[JsonSerializable(typeof(CompilerProfileReport))]
[JsonSerializable(typeof(CompilerProjectContext))]
[JsonSerializable(typeof(CompilerToolingRequest))]
[JsonSerializable(typeof(CompilerToolingResponse))]
internal partial class MiryoJsonContext : JsonSerializerContext
{
}

/// <summary>Compact single-line JSON context for stdin/stdout IPC with <c>server-manager</c> and <c>mahoc --batch</c>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CompilerProjectContext))]
[JsonSerializable(typeof(CompilerToolingRequest))]
[JsonSerializable(typeof(CompilerToolingResponse))]
[JsonSerializable(typeof(MahocBatchJobRequest))]
[JsonSerializable(typeof(MahocBatchJobResponse))]
[JsonSerializable(typeof(MahocPipeAnalysisSummary))]
[JsonSerializable(typeof(CompilerProfileReport))]
[JsonSerializable(typeof(CompilerStageTiming))]
[JsonSerializable(typeof(CompilerStageTiming[]))]
public partial class MiryoCompactJsonContext : JsonSerializerContext
{
}

