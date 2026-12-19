using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Maho.Metadata;
using Maho.Tooling;

namespace Maho;

/// <summary>
/// AOT-safe JSON converter for <see cref="DiagnosticInfo.CustomData"/> dictionary values
/// without relying on reflection-based serialization of <see cref="object"/>.
/// </summary>
internal sealed class DiagnosticCustomDataConverter : JsonConverter<IReadOnlyDictionary<string, object?>>
{
    public override IReadOnlyDictionary<string, object?> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return new Dictionary<string, object?>();

        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected object start for CustomData.");

        var result = new Dictionary<string, object?>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return result;

            string key = reader.GetString() ?? string.Empty;
            reader.Read();
            result[key] = ReadValue(ref reader);
        }

        throw new JsonException("Unexpected end of JSON while reading CustomData.");
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (k, v) in value)
        {
            writer.WritePropertyName(k);
            WriteValue(writer, v);
        }
        writer.WriteEndObject();
    }

    private static object? ReadValue(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.Null => null,
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Number => reader.TryGetInt64(out long l) ? l : reader.GetDouble(),
        _ => JsonElement.ParseValue(ref reader)
    };

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case JsonElement elem:
                elem.WriteTo(writer);
                break;
            case JsonNode node:
                node.WriteTo(writer);
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }
}

/// <summary>Source-generated JSON serialization context for Maho public diagnostic and tooling DTOs.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(DiagnosticInfo))]
[JsonSerializable(typeof(IReadOnlyList<DiagnosticInfo>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(DefinitionLocation))]
[JsonSerializable(typeof(IReadOnlyList<ReferenceLocation>))]
[JsonSerializable(typeof(HoverInfo))]
[JsonSerializable(typeof(IReadOnlyList<DocumentSymbolInfo>))]
[JsonSerializable(typeof(IReadOnlyList<CodeLensInfo>))]
[JsonSerializable(typeof(IReadOnlyList<CompletionItemInfo>))]
[JsonSerializable(typeof(SignatureHelpInfo))]
[JsonSerializable(typeof(IReadOnlyList<SemanticTokenInfo>))]
public partial class MahoJsonContext : JsonSerializerContext
{
}

/// <summary>Source-generated compact JSON serialization context matching <see cref="JsonSerializerDefaults.Web"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DefinitionLocation))]
[JsonSerializable(typeof(IReadOnlyList<ReferenceLocation>))]
[JsonSerializable(typeof(HoverInfo))]
[JsonSerializable(typeof(IReadOnlyList<DocumentSymbolInfo>))]
[JsonSerializable(typeof(IReadOnlyList<CodeLensInfo>))]
[JsonSerializable(typeof(IReadOnlyList<CompletionItemInfo>))]
[JsonSerializable(typeof(SignatureHelpInfo))]
[JsonSerializable(typeof(IReadOnlyList<SemanticTokenInfo>))]
public partial class MahoWebJsonContext : JsonSerializerContext
{
}

/// <summary>Source-generated JSON serialization context for <see cref="CompilerMetadataTable"/> interchange (<c>.mhproto</c>).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CompilerMetadataTable))]
internal partial class MetadataJsonContext : JsonSerializerContext
{
}

/// <summary>Indented source-generated JSON serialization context for <see cref="CompilerMetadataTable"/> interchange.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(CompilerMetadataTable))]
internal partial class MetadataIndentedJsonContext : JsonSerializerContext
{
}

