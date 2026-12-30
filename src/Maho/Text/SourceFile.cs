namespace Maho.Text;

/// <summary> Describes one source file load request. </summary>
internal readonly struct SourceFile
{
    /// <summary> File system path for the source file. </summary>
    public string FilePath { get; }

    /// <summary> Creates one source-file descriptor. </summary>
    public SourceFile(string filePath) => FilePath = filePath;
}
