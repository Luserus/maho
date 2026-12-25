using System;
using System.Text;

namespace Eil2LlvmIr.Target;

/// <summary>Shared naming helpers (logical module names stay PascalCase; output artifact files default to kebab-case).</summary>
public static class NameUtils
{
    /// <summary>Converts a PascalCase, snake_case, or dot-separated name into kebab-case for output artifact filenames.</summary>
    public static string ToKebabCase(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "output";

        var sb = new StringBuilder(name.Length + 4);
        bool prevDash = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is '.' or '_' or ' ' or '-' or ':')
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append('-');
                    prevDash = true;
                }
                continue;
            }

            if (char.IsUpper(c))
            {
                bool prevLowerOrDigit = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
                bool nextLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                bool prevUpper = i > 0 && char.IsUpper(name[i - 1]);
                if (sb.Length > 0 && !prevDash && (prevLowerOrDigit || (prevUpper && nextLower)))
                    sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
                prevDash = false;
            }
            else
            {
                sb.Append(char.ToLowerInvariant(c));
                prevDash = false;
            }
        }

        string result = sb.ToString().Trim('-');
        return result.Length == 0 ? "output" : result;
    }
}

