namespace Eil2LlvmIr.Diagnostics;

/// <summary>Severity level for diagnostics emitted by <c>eil2llvmir</c>.</summary>
public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error
}

/// <summary>Structured diagnostic emitted by <c>eil2llvmir</c> using unified <c>EI1xxx</c> codes.</summary>
public readonly record struct Eil2LlvmIrDiagnostic(
    string Code,
    DiagnosticSeverity Severity,
    string Message,
    string? Context = null)
{
    /// <summary>Formats the diagnostic as <c>severity code [context]: message</c>.</summary>
    public override string ToString()
    {
        string sev = Severity switch
        {
            DiagnosticSeverity.Info => "info",
            DiagnosticSeverity.Warning => "warning",
            _ => "error"
        };
        return string.IsNullOrEmpty(Context)
            ? $"{sev} {Code}: {Message}"
            : $"{sev} {Code} [{Context}]: {Message}";
    }
}

/// <summary>Canonical unified <c>EI1xxx</c> diagnostic codes for the <c>eil2llvmir</c> backend.</summary>
public static class DiagnosticCodes
{
    public const string InputError = "EI1001";
    public const string MissingModuleRef = "EI1002";
    public const string InvalidTargetOrOption = "EI1003";
    public const string UnresolvedToken = "EI1004";
    public const string UnsupportedOpcode = "EI1005";
    public const string UnsupportedSyscall = "EI1006";
    public const string GcDisabled = "EI1007";
    public const string MonoDepthExceeded = "EI1008";
    public const string IrVerificationFailed = "EI1009";
    public const string DynamicFeatureDeferred = "EI1010";
    public const string EhUnsupported = "EI1011";
    public const string ReflectionMetadataStripped = "EI1012";
    public const string ReflectionEmitUnavailable = "EI1013";
}

