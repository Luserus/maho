using System;
using System.Collections.Generic;
using System.Text;

namespace Miryo.Toolchain;

/// <summary>Verbosity level for CLI output across Miryo commands.</summary>
public enum MiryoVerbosity : byte
{
    None,
    Verbose
}

/// <summary>Detail level for Miryo and toolchain profiling output.</summary>
public enum MiryoProfileMode : byte
{
    None,
    Concise,
    Verbose
}

/// <summary>
/// Parsed representation of a Miryo command-line invocation, supporting optional
/// bracketed toolchain properties (e.g. [--v=0.3 --profile=concise]) alongside
/// standard commands and flags.
/// </summary>
public sealed class MiryoInvocation
{
    public string Command { get; }
    public IReadOnlyDictionary<string, string> Properties { get; }
    public string[] Arguments { get; }
    public string TargetVersion { get; }
    public string? ColorMode { get; }
    public bool RelativePaths { get; }
    public string? OptionError { get; }
    public MiryoVerbosity? Verbosity { get; }
    public MiryoProfileMode ProfileMode { get; }

    /// <summary>
    /// Initializes a new <see cref="MiryoInvocation"/> with parsed command metadata and arguments.
    /// </summary>
    /// <param name="command">The normalized primary command name.</param>
    /// <param name="properties">Parsed bracketed property key-value pairs.</param>
    /// <param name="arguments">Remaining positional and flag arguments.</param>
    /// <param name="targetVersion">Resolved toolchain version for the invocation.</param>
    /// <param name="colorMode">Optional color output mode specified via flag or property.</param>
    /// <param name="relativePaths">Whether Miryo displays file paths relative to the current working directory (defaults to <see langword="true"/>).</param>
    /// <param name="optionError">Optional option validation error message encountered during parsing.</param>
    /// <param name="verbosity">Optional explicit verbosity override (<c>none</c> or <c>verbose</c>).</param>
    /// <param name="profileMode">Optional profiling detail level (<c>none</c>, <c>concise</c>, or <c>verbose</c>).</param>
    public MiryoInvocation(
        string command,
        IReadOnlyDictionary<string, string> properties,
        string[] arguments,
        string targetVersion,
        string? colorMode = null,
        bool relativePaths = true,
        string? optionError = null,
        MiryoVerbosity? verbosity = null,
        MiryoProfileMode profileMode = MiryoProfileMode.None)
    {
        Command = command;
        Properties = properties;
        Arguments = arguments;
        TargetVersion = targetVersion;
        ColorMode = colorMode;
        RelativePaths = relativePaths;
        OptionError = optionError;
        Verbosity = verbosity;
        ProfileMode = profileMode;
    }

    /// <summary>
    /// Parses process arguments into a <see cref="MiryoInvocation"/>.
    /// Extracts bracketed properties <c>[--k=v --flag ...]</c>, extracts the primary command,
    /// and collects remaining arguments.
    /// </summary>
    public static MiryoInvocation Parse(string[] args, string? defaultVersion = null)
    {
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var remaining = new List<string>();
        string? command = null;
        string? colorMode = null;
        bool relativePaths = true;
        MiryoVerbosity? verbosity = null;
        MiryoProfileMode profileMode = MiryoProfileMode.None;
        string? optionError = null;

        int i = 0;
        while (i < args.Length)
        {
            string token = args[i];

            if (token == "--")
            {
                while (i < args.Length)
                    remaining.Add(args[i++]);
                break;
            }

            // Detect start of bracketed property expression: e.g. "[--v=0.3]" or "[--v=0.3" "--profile=concise]"
            if (token.StartsWith('['))
            {
                var bracketTokens = new List<string>();
                bool closed = false;

                while (i < args.Length)
                {
                    string part = args[i++];
                    bool endsBlock = part.EndsWith(']');
                    if (bracketTokens.Count == 0 && part.StartsWith('['))
                        part = part[1..];
                    if (endsBlock)
                    {
                        part = part[..^1];
                        closed = true;
                    }

                    if (!string.IsNullOrEmpty(part))
                        bracketTokens.Add(part);

                    if (closed)
                        break;
                }

                if (!closed)
                {
                    optionError ??= "unclosed '[' in Miryo properties.";
                    continue;
                }

                ParseProperties(bracketTokens, properties, ref optionError);
                continue;
            }

            if (token == "--relative-paths")
            {
                relativePaths = true;
                i++;
                continue;
            }

            if (token.StartsWith("--relative-paths=", StringComparison.OrdinalIgnoreCase))
            {
                string rawBool = token[(token.IndexOf('=') + 1)..];
                if (TryParseBoolToken(rawBool, out bool parsedEq))
                    relativePaths = parsedEq;
                else
                    optionError ??= $"invalid value '{rawBool}' for --relative-paths. Expected 'true' or 'false'.";
                i++;
                continue;
            }

            if (token == "--full-paths")
            {
                relativePaths = false;
                i++;
                continue;
            }

            if (token == "--verbosity")
            {
                optionError ??= "option '--verbosity' requires '=' syntax (use --verbosity=<none|verbose>).";
                i++;
                continue;
            }

            if (token.StartsWith("--verbosity=", StringComparison.OrdinalIgnoreCase))
            {
                string rawVerb = token[(token.IndexOf('=') + 1)..];
                if (TryParseVerbosity(rawVerb, out var parsedEqVerb))
                    verbosity = parsedEqVerb;
                else
                    optionError ??= $"invalid value '{rawVerb}' for --verbosity. Expected 'none' or 'verbose'.";
                i++;
                continue;
            }

            if (token == "--verbose")
            {
                verbosity = MiryoVerbosity.Verbose;
                i++;
                continue;
            }

            if (token is "--quiet" or "-q")
            {
                verbosity = MiryoVerbosity.None;
                i++;
                continue;
            }

            if (token == "--color")
            {
                colorMode = "always";
                if (command is not null)
                    remaining.Add(token);
                i++;
                continue;
            }

            if (token.StartsWith("--color=", StringComparison.OrdinalIgnoreCase))
            {
                colorMode = token[(token.IndexOf('=') + 1)..].ToLowerInvariant();
                if (command is not null)
                    remaining.Add(token);
                i++;
                continue;
            }

            if (command is null)
            {
                command = token;
                i++;
                continue;
            }

            remaining.Add(token);
            i++;
        }

        command ??= "help";

        if (properties.TryGetValue("color", out string? propColor) && !string.IsNullOrWhiteSpace(propColor))
            colorMode ??= propColor.ToLowerInvariant();

        string? propRelRaw = null;
        if (properties.TryGetValue("relative_paths", out string? pRelUnder))
            propRelRaw = pRelUnder;
        else if (properties.TryGetValue("relative-paths", out string? pRelDash))
            propRelRaw = pRelDash;

        if (!string.IsNullOrWhiteSpace(propRelRaw))
        {
            if (TryParseBoolToken(propRelRaw, out bool parsedPropRel))
                relativePaths = parsedPropRel;
            else
                optionError ??= $"invalid value '{propRelRaw}' for relative_paths. Expected 'true' or 'false'.";
        }

        if (properties.TryGetValue("profile", out string? propProfile) && !string.IsNullOrWhiteSpace(propProfile))
        {
            if (string.Equals(propProfile, "true", StringComparison.OrdinalIgnoreCase))
                profileMode = MiryoProfileMode.Concise;
            else if (TryParseProfileMode(propProfile, out var parsedProfileMode))
                profileMode = parsedProfileMode;
            else
                optionError ??= $"invalid value '{propProfile}' for --profile. Expected 'concise', 'verbose', or 'none'.";
        }

        // Determine target version: explicit property takes precedence, followed by default, then fallback
        string version;
        if (properties.TryGetValue("v", out string? propV) && !string.IsNullOrWhiteSpace(propV))
            version = MahoPaths.NormalizeVersion(propV);
        else if (properties.TryGetValue("version", out string? propVer) && !string.IsNullOrWhiteSpace(propVer))
            version = MahoPaths.NormalizeVersion(propVer);
        else if (!string.IsNullOrWhiteSpace(defaultVersion))
            version = MahoPaths.NormalizeVersion(defaultVersion);
        else
            version = MahoPaths.DefaultFrontendVersion;

        return new MiryoInvocation(command.ToLowerInvariant(), properties, remaining.ToArray(), version, colorMode, relativePaths, optionError, verbosity, profileMode);
    }

    public static bool TryParseProfileMode(string value, out MiryoProfileMode result)
    {
        if (string.Equals(value, "concise", StringComparison.OrdinalIgnoreCase))
        {
            result = MiryoProfileMode.Concise;
            return true;
        }
        if (string.Equals(value, "verbose", StringComparison.OrdinalIgnoreCase))
        {
            result = MiryoProfileMode.Verbose;
            return true;
        }
        if (string.Equals(value, "none", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
        {
            result = MiryoProfileMode.None;
            return true;
        }
        result = MiryoProfileMode.None;
        return false;
    }

    public static bool TryParseVerbosity(string value, out MiryoVerbosity result)
    {
        if (string.Equals(value, "none", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "quiet", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "silent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
        {
            result = MiryoVerbosity.None;
            return true;
        }
        if (string.Equals(value, "verbose", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "normal", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "detailed", StringComparison.OrdinalIgnoreCase))
        {
            result = MiryoVerbosity.Verbose;
            return true;
        }
        result = MiryoVerbosity.None;
        return false;
    }

    private static bool TryParseBoolToken(string value, out bool result)
    {
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "on", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }
        if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "no", StringComparison.OrdinalIgnoreCase))
        {
            result = false;
            return true;
        }
        result = false;
        return false;
    }

    /// <summary> Parses whitespace-separated <c>--key=value</c>, <c>-k=value</c>, <c>--flag</c>, or plain flag tokens into <paramref name="properties"/>. </summary>
    private static void ParseProperties(List<string> rawTokens, Dictionary<string, string> properties, ref string? optionError)
    {
        foreach (string rawToken in rawTokens)
        {
            string trimmed = rawToken.Trim();
            if (trimmed.Length == 0)
                continue;

            // Split on internal whitespace in case multiple flags arrived in a single quoted/arg token.
            foreach (string token in SplitWhitespacePreservingQuotes(trimmed))
            {
                if (token.EndsWith(',') || token.EndsWith(';'))
                {
                    optionError ??= $"unexpected separator in bracketed property '{token}'. Use whitespace-separated '--key=value' or '--flag' syntax instead of commas or semicolons.";
                    return;
                }

                int eq = token.IndexOf('=');
                if (eq >= 0)
                {
                    string rawKey = token[..eq].Trim();
                    if (rawKey.Contains(':'))
                    {
                        optionError ??= $"invalid bracketed property '{token}'. Use '--key=value' syntax instead of 'key: value'.";
                        return;
                    }

                    string key = rawKey.StartsWith("--", StringComparison.Ordinal)
                        ? rawKey[2..]
                        : (rawKey.StartsWith('-') ? rawKey[1..] : rawKey);

                    if (string.IsNullOrWhiteSpace(key))
                    {
                        optionError ??= $"invalid bracketed property '{token}'. Expected '--key=value' or 'key=value'.";
                        return;
                    }

                    string val = token[(eq + 1)..].Trim();
                    if (val.Length >= 2 && ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
                        val = val[1..^1];

                    properties[key] = val;
                }
                else
                {
                    if (token.Contains(':'))
                    {
                        optionError ??= $"invalid bracketed property '{token}'. Use '--key=value' syntax instead of 'key: value'.";
                        return;
                    }

                    string key = token.StartsWith("--", StringComparison.Ordinal)
                        ? token[2..]
                        : (token.StartsWith('-') ? token[1..] : token);

                    if (string.IsNullOrWhiteSpace(key))
                    {
                        optionError ??= $"invalid bracketed property '{token}'. Expected '--flag' or '--key=value'.";
                        return;
                    }

                    properties[key] = "true";
                }
            }
        }
    }

    private static List<string> SplitWhitespacePreservingQuotes(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (quote != '\0')
            {
                current.Append(c);
                if (c == quote)
                    quote = '\0';
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                current.Append(c);
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            result.Add(current.ToString());

        return result;
    }
}
