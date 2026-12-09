using System;

namespace Maho;

/// <summary>
/// Intentional placeholder exception thrown when compilation reaches an unimplemented stage.
/// Holds the compilation produced up to the boundary.
/// </summary>
public sealed class CompilerPipelineNotImplementedException : Exception
{
    /// <summary> The compilation produced prior to reaching the unimplemented stage. </summary>
    public Compilation Compilation { get; }

    /// <summary>
    /// Initializes a new <see cref="CompilerPipelineNotImplementedException"/> with an error message and partial compilation.
    /// </summary>
    /// <param name="message">Description of the unimplemented pipeline stage.</param>
    /// <param name="compilation">The <see cref="Compilation"/> produced prior to the unimplemented stage.</param>
    public CompilerPipelineNotImplementedException(string message, Compilation compilation)
        : base(message)
    {
        Compilation = compilation;
    }
}
