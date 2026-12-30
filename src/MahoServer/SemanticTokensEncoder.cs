using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Maho.Server;

/// <summary>
/// Defines the canonical LSP semantic tokens legend and delta-encodes Maho semantic token payloads.
/// </summary>
public static class SemanticTokensEncoder
{
    public static readonly string[] TokenTypes =
    [
        "namespace",
        "type",
        "class",
        "enum",
        "interface",
        "struct",
        "typeParameter",
        "parameter",
        "variable",
        "property",
        "enumMember",
        "function",
        "method",
        "macro",
        "keyword",
        "modifier",
        "comment",
        "string",
        "number",
        "operator",
        "decorator",
        "escapeSequence",
        "label"
    ];

    public static readonly string[] TokenModifiers =
    [
        "declaration",
        "readonly",
        "static",
        "defaultLibrary",
        "documentation",
        "control"
    ];

    private static readonly Dictionary<string, int> TypeIndexMap = BuildIndexMap(TokenTypes);
    private static readonly Dictionary<string, int> ModifierBitMap = BuildBitMap(TokenModifiers);

    /// <summary>Maps each semantic token type name to its zero-based index in the legend array.</summary>
    private static Dictionary<string, int> BuildIndexMap(string[] items)
    {
        var map = new Dictionary<string, int>(items.Length, StringComparer.Ordinal);
        for (int i = 0; i < items.Length; i++)
            map[items[i]] = i;
        return map;
    }

    /// <summary>Maps each semantic token modifier name to its single-bit flag in the legend bitmask.</summary>
    private static Dictionary<string, int> BuildBitMap(string[] items)
    {
        var map = new Dictionary<string, int>(items.Length, StringComparer.Ordinal);
        for (int i = 0; i < items.Length && i < 31; i++)
            map[items[i]] = 1 << i;
        return map;
    }

    /// <summary>
    /// Encodes JSON array of compiler <c>SemanticTokenInfo</c> items into the LSP 5-integer delta format.
    /// Optionally restricts output to tokens intersecting the 0-based inclusive-start / exclusive-end line range.
    /// </summary>
    public static int[] Encode(
        JsonElement? resultElement,
        int? rangeStartLine0 = null,
        int? rangeStartChar0 = null,
        int? rangeEndLine0 = null,
        int? rangeEndChar0 = null,
        Func<int, int, int, (int Col0, int Length)>? utf8ToClientSpan = null)
    {
        if (resultElement is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() == 0)
            return [];

        var data = new List<int>(arr.GetArrayLength() * 5);
        int prevLine = 0;
        int prevCol = 0;
        int fallbackType = TypeIndexMap["variable"];

        foreach (var item in arr.EnumerateArray())
        {
            int line0 = (item.TryGetProperty("line", out var l) ? l.GetInt32() : 1) - 1;
            int col0 = (item.TryGetProperty("column", out var c) ? c.GetInt32() : 1) - 1;
            int len = item.TryGetProperty("length", out var lenProp) ? lenProp.GetInt32() : 0;
            if (line0 < 0 || col0 < 0 || len <= 0)
                continue;

            if (rangeStartLine0.HasValue && rangeEndLine0.HasValue)
            {
                if (line0 < rangeStartLine0.Value || line0 > rangeEndLine0.Value)
                    continue;
                if (line0 == rangeStartLine0.Value && rangeStartChar0.HasValue && col0 + len <= rangeStartChar0.Value)
                    continue;
                if (line0 == rangeEndLine0.Value && rangeEndChar0.HasValue && col0 >= rangeEndChar0.Value)
                    continue;
            }

            if (utf8ToClientSpan is not null)
            {
                (col0, len) = utf8ToClientSpan(line0, col0, len);
                if (col0 < 0 || len <= 0)
                    continue;
            }

            if (line0 < prevLine || (line0 == prevLine && col0 < prevCol))
                continue;

            string? tokenTypeName = item.TryGetProperty("tokenType", out var ttProp) ? ttProp.GetString() : null;
            int typeIndex = tokenTypeName is not null && TypeIndexMap.TryGetValue(tokenTypeName, out int idx)
                ? idx
                : fallbackType;

            int modMask = 0;
            if (item.TryGetProperty("modifiers", out var modsProp) && modsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var modElem in modsProp.EnumerateArray())
                {
                    if (modElem.GetString() is { } modName && ModifierBitMap.TryGetValue(modName, out int bit))
                        modMask |= bit;
                }
            }

            int deltaLine = line0 - prevLine;
            int deltaCol = deltaLine == 0 ? col0 - prevCol : col0;

            data.Add(deltaLine);
            data.Add(deltaCol);
            data.Add(len);
            data.Add(typeIndex);
            data.Add(modMask);

            prevLine = line0;
            prevCol = col0;
        }

        return data.ToArray();
    }
}

