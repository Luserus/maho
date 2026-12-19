using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Maho.Syntax;

namespace Maho;

/// <summary>
/// Provides JSON serialization abstractions for Maho compilation artifacts,
/// syntax trees, and diagnostics.
/// </summary>
public static class CompilationJsonExtensions
{
    /// <summary>
    /// Serializes the <see cref="Compilation"/> into a JSON string.
    /// </summary>
    public static string ToJson(this Compilation compilation, JsonSerializerOptions? options = null)
    {
        var node = compilation.ToJsonNode();
        return options is null
            ? node.ToJsonString(MahoJsonContext.Default.Options)
            : node.ToJsonString(options);
    }

    /// <summary>
    /// Converts the <see cref="Compilation"/> into a structured <see cref="JsonNode"/>.
    /// </summary>
    public static JsonNode ToJsonNode(this Compilation compilation)
    {
        var filesArray = new JsonArray();

        foreach (var tree in compilation.SyntaxTrees)
        {
            var fileObj = new JsonObject
            {
                ["filePath"] = tree.FilePath,
                ["hasErrors"] = tree.HasErrors,
                ["diagnostics"] = JsonSerializer.SerializeToNode(tree.Diagnostics, MahoJsonContext.Default.IReadOnlyListDiagnosticInfo)
            };
            filesArray.Add((JsonNode)fileObj);
        }

        foreach (var (path, (errorMsg, isInternal)) in compilation.FileErrors)
        {
            var errObj = new JsonObject
            {
                ["filePath"] = path,
                ["hasErrors"] = true,
                ["analysisError"] = errorMsg,
                ["isInternalError"] = isInternal
            };
            filesArray.Add((JsonNode)errObj);
        }

        return new JsonObject
        {
            ["projectName"] = compilation.ProjectName,
            ["entryFile"] = compilation.EntryFile,
            ["hasErrors"] = compilation.HasErrors,
            ["elapsedTicks"] = compilation.Elapsed.Ticks,
            ["files"] = filesArray,
            ["diagnostics"] = JsonSerializer.SerializeToNode(compilation.Diagnostics, MahoJsonContext.Default.IReadOnlyListDiagnosticInfo)
        };
    }

    /// <summary>
    /// Serializes a <see cref="SyntaxTree"/> into a JSON string.
    /// </summary>
    public static string ToJson(this SyntaxTree syntaxTree, JsonSerializerOptions? options = null)
    {
        var node = syntaxTree.ToJsonNode();
        return options is null
            ? node.ToJsonString(MahoJsonContext.Default.Options)
            : node.ToJsonString(options);
    }

    /// <summary>
    /// Converts a <see cref="SyntaxTree"/> into a structured <see cref="JsonNode"/>.
    /// </summary>
    public static JsonNode ToJsonNode(this SyntaxTree syntaxTree)
    {
        return new JsonObject
        {
            ["filePath"] = syntaxTree.FilePath,
            ["hasErrors"] = syntaxTree.HasErrors,
            ["diagnostics"] = JsonSerializer.SerializeToNode(syntaxTree.Diagnostics, MahoJsonContext.Default.IReadOnlyListDiagnosticInfo)
        };
    }

    /// <summary>
    /// Serializes a <see cref="DiagnosticInfo"/> into a JSON string.
    /// </summary>
    public static string ToJson(this DiagnosticInfo diagnostic, JsonSerializerOptions? options = null) =>
        JsonSerializer.Serialize(diagnostic, MahoJsonContext.Default.DiagnosticInfo);
}
