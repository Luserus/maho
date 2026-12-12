namespace Maho.Tests;

public sealed class ScriptingTests
{
    [Fact]
    public void SingleFile_EnablesTopLevelByDefault_ForScripting()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_script_test_" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);

        try
        {
            string scriptFile = Path.Combine(tempDir, "Script.mh");
            File.WriteAllText(scriptFile, """
                [IntrinsicType("Layout")] interface Layout;
                [IntrinsicType("Sized")] interface Sized : Layout;
                [IntrinsicType("Unsized")] interface Unsized : Layout;
                attribute IntrinsicType(name: Str&);
                [IntrinsicType("UInt8")] struct UInt8;
                [IntrinsicType("Int8")] struct Int8;
                [IntrinsicType("Int64")] struct Int64;
                [IntrinsicType("NUInt")] struct NUInt;
                [IntrinsicType("Slice")] struct Slice<T, D : int = 1>;
                [IntrinsicType("Metadata")] struct Metadata<T> where T : Layout;
                [IntrinsicType("Reference")] struct Reference<T> where T : Layout { p: NUInt; metadata: Metadata<T>; }
                [IntrinsicType("Pointer")] struct Pointer<T> where T : Layout { p: NUInt; metadata: Metadata<T>; }
                [IntrinsicType("Str")] struct Str { data: UInt8[]; }
                [IntrinsicType("Int32")] struct Int32;
                [IntrinsicType("ValueType")] struct ValType;
                [IntrinsicType("Struct")] struct Struct : ValType;

                let x = 10;
                let y = 20;
                return x + y;
                """);

            // CompileFiles with a single file should enable top-level statements by default
            var result = MahoCompiler.AnalyzeFiles([scriptFile]);

            Assert.False(result.HasErrors);
            Assert.Single(result.Files);
            Assert.Equal(scriptFile, result.EntryFile);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void SingleFile_WithPragmaToplevelDisable_RejectsTopLevelStatements()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_script_test_" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);

        try
        {
            string scriptFile = Path.Combine(tempDir, "Script.mh");
            File.WriteAllText(scriptFile, """
                #pragma toplevel disable

                var x = 10;
                return x;
                """);

            var result = MahoCompiler.AnalyzeFiles([scriptFile]);

            Assert.True(result.HasErrors);
            var fileResult = Assert.Single(result.Files);
            Assert.NotNull(fileResult);
            Assert.Contains(fileResult.Diagnostics, d => d.Code == "MH0160");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MultiFile_DoesNotEnableTopLevelByDefault_WithoutEntryFileOrPragma()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_script_test_" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);

        try
        {
            string file1 = Path.Combine(tempDir, "File1.mh");
            string file2 = Path.Combine(tempDir, "File2.mh");

            File.WriteAllText(file1, """
                let x = 10;
                return x;
                """);
            File.WriteAllText(file2, """
                public struct Foo;
                """);

            var result = MahoCompiler.AnalyzeFiles([file1, file2]);

            // File1 should fail with MH0011 because implicit top-level is not enabled by default for multi-file batches
            Assert.True(result.HasErrors);
            var file1Result = Assert.Single(result.Files, f => f.FilePath == file1);
            Assert.NotNull(file1Result);
            Assert.Contains(file1Result.Diagnostics, d => d.Code == "MH0160");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ParallelParsing_ProducesDeterministicAndIdenticalOutputs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_parallel_test_" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);

        try
        {
            string[] filePaths = new string[10];
            for (int i = 0; i < 10; i++)
            {
                filePaths[i] = Path.Combine(tempDir, $"Module_{i:D2}.mh");
                File.WriteAllText(filePaths[i], $$"""
                    namespace Module_{{i:D2}};

                    public struct Type_{{i:D2}}
                    {
                        public struct int;
                        public id: int;
                    }
                    """);
            }

            var result = MahoCompiler.AnalyzeFiles(filePaths);

            Assert.False(result.HasErrors);
            Assert.Equal(10, result.Files.Count);

            // Files must be in exact source order
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(filePaths[i], result.Files[i].FilePath);
                Assert.NotNull(result.Files[i]);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }
}
