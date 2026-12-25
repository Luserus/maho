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

/// <summary>
/// Parsed representation of a Miryo command-line invocation, supporting optional
/// bracketed toolchain properties (e.g. [v: 1.0, target: release]) alongside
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
    public MiryoInvocation(
        string command,
        IReadOnlyDictionary<string, string> properties,
        string[] arguments,
        string targetVersion,
        string? colorMode = null,
        bool relativePaths = true,
        string? optionError = null,
        MiryoVerbosity? verbosity = null)
    {
        Command = command;
        Properties = properties;
        Arguments = arguments;
        TargetVersion = targetVersion;
        ColorMode = colorMode;
        RelativePaths = relativePaths;
        OptionError = optionError;
        Verbosity = verbosity;
    }

    /// <summary>
    /// Parses process arguments into a <see cref="MiryoInvocation"/>.
    /// Extracts bracketed properties `[k: v, ...]`, extracts the primary command,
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

            // Detect start of bracketed property expression: e.g. "[v: 1.0]" or "[v:" "1.0]"
            if (token.StartsWith('[') || (token == "["))
            {
                var bracketContent = new StringBuilder();

                while (i < args.Length)
                {
                    string part = args[i];
                    bracketContent.Append(part).Append(' ');
                    if (part.EndsWith(']'))
                    {
                        i++;
                        break;
                    }
                    i++;
                }

                string raw = bracketContent.ToString().Trim();
                if (raw.StartsWith('[')) raw = raw[1..];
                if (raw.EndsWith(']')) raw = raw[..^1];

                ParseProperties(raw, properties);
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

        return new MiryoInvocation(command.ToLowerInvariant(), properties, remaining.ToArray(), version, colorMode, relativePaths, optionError, verbosity);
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

    /// <summary> Parses comma- or semicolon-delimited <c>key: value</c> or <c>key=value</c> pairs into <paramref name="properties"/>. </summary>
    private static void ParseProperties(string raw, Dictionary<string, string> properties)
    {
        // Format: "k: v, k2: v2" or "k=v"
        string[] pairs = raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string pair in pairs)
        {
            int sep = pair.IndexOf(':');
            if (sep < 0)
                sep = pair.IndexOf('=');

            if (sep > 0)
            {
                string key = pair[..sep].Trim();
                string val = pair[(sep + 1)..].Trim();
                // strip quotes if present
                if ((val.StartsWith('"') && val.EndsWith('"')) || (val.StartsWith('\'') && val.EndsWith('\'')))
                    val = val[1..^1];

                properties[key] = val;
            }
            else if (!string.IsNullOrWhiteSpace(pair))
            {
                properties[pair.Trim()] = "true";
            }
        }
    }
}
