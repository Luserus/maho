using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Maho.Server;
using Miryo;

namespace Maho.Tests;

[Collection("ProcessState")]
public sealed class LanguageServerTests
{
    private static string GetIntegrationDemoMainPath() =>
        TestWorkspaceHelper.GetFile("IntegrationDemo", "src", "Main.mh");

    private static (int Line, int Column) FindZeroBasedPosition(string text, string marker)
    {
        int idx = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(idx >= 0, $"Marker '{marker}' not found.");
        int line = 0;
        int col = 0;
        for (int i = 0; i < idx; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                col = 0;
            }
            else
            {
                col++;
            }
        }
        return (line, col);
    }

    private static (int Line, int Column) FindOneBasedPosition(string text, string marker)
    {
        var (l, c) = FindZeroBasedPosition(text, marker);
        return (l + 1, c + 1);
    }

    private static Task WriteJsonAsync(LspTransport transport, object payload, CancellationToken ct) =>
        transport.WriteMessageAsync(System.Text.Json.JsonSerializer.SerializeToNode(payload, System.Text.Json.JsonSerializerOptions.Web)!, ct);

    private static async Task<JsonDocument> ReadUntilMethodOrIdAsync(
        LspTransport transport,
        int? expectedId,
        string? expectedMethod,
        CancellationToken ct,
        string? expectedUri = null)
    {
        while (true)
        {
            JsonDocument? doc = await transport.ReadMessageAsync(ct);
            Assert.NotNull(doc);
            var root = doc!.RootElement;

            if (expectedId is int id &&
                root.TryGetProperty("id", out var idProp) &&
                idProp.ValueKind == JsonValueKind.Number &&
                idProp.GetInt32() == id)
            {
                return doc;
            }

            if (expectedMethod is not null &&
                root.TryGetProperty("method", out var methodProp) &&
                string.Equals(methodProp.GetString(), expectedMethod, StringComparison.Ordinal))
            {
                if (expectedUri is null ||
                    (root.TryGetProperty("params", out var p) &&
                     p.TryGetProperty("uri", out var uriProp) &&
                     string.Equals(uriProp.GetString(), expectedUri, StringComparison.OrdinalIgnoreCase)))
                {
                    return doc;
                }
            }

            doc.Dispose();
        }
    }

    [Fact]
    public async Task LspStdioHost_FullLifecycle_IntegrationDemo_SupportsTokensDiagnosticsAndNavigation()
    {
        string mainPath = GetIntegrationDemoMainPath();
        string mainText = File.ReadAllText(mainPath);
        string mainUri = new Uri(mainPath).AbsoluteUri;

        using var clientToServer = new BlockingPipeStream();
        using var serverToClient = new BlockingPipeStream();

        var host = new LspStdioHost(
            MiryoCommandLine.ToolchainVersion,
            mahoHome: null,
            filePath =>
            {
                var miryoCtx = MiryoCommandLine.ResolveProjectContextForFile(filePath, MiryoCommandLine.ToolchainVersion);
                if (miryoCtx is null)
                    return null;
                string json = JsonSerializer.Serialize(miryoCtx, Miryo.Toolchain.MiryoCompactJsonContext.Default.CompilerProjectContext);
                return JsonSerializer.Deserialize(json, MahoServerJsonContext.Default.CompilerProjectContext);
            },
            clientToServer,
            serverToClient);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task<int> hostTask = Task.Run(() => host.RunAsync(cts.Token), cts.Token);
        var client = new LspTransport(serverToClient, clientToServer);

        try
        {
            // 1. initialize
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    processId = Environment.ProcessId,
                    rootUri = new Uri(Path.GetDirectoryName(Path.GetDirectoryName(mainPath)!)!).AbsoluteUri,
                    capabilities = new
                    {
                        workspace = new { semanticTokens = new { refreshSupport = true } }
                    }
                }
            }, cts.Token);

            using (var initResp = await ReadUntilMethodOrIdAsync(client, expectedId: 1, null, cts.Token))
            {
                var caps = initResp.RootElement.GetProperty("result").GetProperty("capabilities");
                var legend = caps.GetProperty("semanticTokensProvider").GetProperty("legend");
                var tokenTypes = legend.GetProperty("tokenTypes").EnumerateArray().Select(e => e.GetString()!).ToArray();
                var tokenModifiers = legend.GetProperty("tokenModifiers").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(SemanticTokensEncoder.TokenTypes, tokenTypes);
                Assert.Equal(SemanticTokensEncoder.TokenModifiers, tokenModifiers);
                Assert.Equal("utf-16", caps.GetProperty("positionEncoding").GetString());
                Assert.False(caps.GetProperty("codeLensProvider").GetProperty("resolveProvider").GetBoolean());
            }

            await WriteJsonAsync(client, new { jsonrpc = "2.0", method = "initialized", @params = new { } }, cts.Token);

            // 2. didOpen -> clean publishDiagnostics
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                method = "textDocument/didOpen",
                @params = new
                {
                    textDocument = new
                    {
                        uri = mainUri,
                        languageId = "maho",
                        version = 1,
                        text = mainText
                    }
                }
            }, cts.Token);

            using (var diagMsg = await ReadUntilMethodOrIdAsync(client, null, "textDocument/publishDiagnostics", cts.Token, mainUri))
            {
                var diags = diagMsg.RootElement.GetProperty("params").GetProperty("diagnostics");
                bool hasErrors = diags.EnumerateArray().Any(d => d.GetProperty("severity").GetInt32() == 1);
                Assert.False(hasErrors, diags.ToString());
            }

            // 3. semanticTokens/full -> verify delta-encoded 5-int tuple stream
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "textDocument/semanticTokens/full",
                @params = new { textDocument = new { uri = mainUri } }
            }, cts.Token);

            using (var semResp = await ReadUntilMethodOrIdAsync(client, expectedId: 2, null, cts.Token))
            {
                var data = semResp.RootElement.GetProperty("result").GetProperty("data").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                Assert.NotEmpty(data);
                Assert.Equal(0, data.Length % 5);

                int line = 0;
                int col = 0;
                for (int i = 0; i < data.Length; i += 5)
                {
                    int deltaLine = data[i];
                    int deltaStart = data[i + 1];
                    int length = data[i + 2];
                    int typeIdx = data[i + 3];

                    Assert.True(deltaLine >= 0);
                    Assert.True(deltaStart >= 0);
                    Assert.True(length > 0);
                    Assert.InRange(typeIdx, 0, SemanticTokensEncoder.TokenTypes.Length - 1);

                    if (deltaLine > 0)
                    {
                        line += deltaLine;
                        col = deltaStart;
                    }
                    else
                    {
                        if (i > 0)
                            Assert.True(deltaStart > 0);
                        col += deltaStart;
                    }
                }
            }

            // 4. documentSymbol
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "textDocument/documentSymbol",
                @params = new { textDocument = new { uri = mainUri } }
            }, cts.Token);

            using (var symResp = await ReadUntilMethodOrIdAsync(client, expectedId: 3, null, cts.Token))
            {
                Assert.True(symResp.RootElement.GetProperty("result").GetArrayLength() > 0);
            }

            // 4b. codeLens
            string macrosPath = Path.Combine(Path.GetDirectoryName(mainPath)!, "Macros.mh");
            string macrosUri = new Uri(macrosPath).AbsoluteUri;
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 31,
                method = "textDocument/codeLens",
                @params = new { textDocument = new { uri = macrosUri } }
            }, cts.Token);

            using (var lensResp = await ReadUntilMethodOrIdAsync(client, expectedId: 31, null, cts.Token))
            {
                var lenses = lensResp.RootElement.GetProperty("result");
                Assert.Equal(JsonValueKind.Array, lenses.ValueKind);
                Assert.True(lenses.GetArrayLength() > 0);
                foreach (var lens in lenses.EnumerateArray())
                {
                    Assert.True(lens.TryGetProperty("range", out _));
                    var cmd = lens.GetProperty("command");
                    Assert.Equal("maho.showReferences", cmd.GetProperty("command").GetString());
                    string? title = cmd.GetProperty("title").GetString();
                    Assert.NotNull(title);
                    Assert.Contains("reference", title, StringComparison.Ordinal);
                    var args = cmd.GetProperty("arguments");
                    Assert.Equal(3, args.GetArrayLength());
                    Assert.Equal(macrosUri, args[0].GetString());
                }
            }

            // 5. hover & definition on $sq macro invocation
            var (sqLine, sqCol) = FindZeroBasedPosition(mainText, "$sq(");
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "textDocument/hover",
                @params = new { textDocument = new { uri = mainUri }, position = new { line = sqLine, character = sqCol } }
            }, cts.Token);

            using (var hoverResp = await ReadUntilMethodOrIdAsync(client, expectedId: 4, null, cts.Token))
            {
                var hoverText = hoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString();
                Assert.NotNull(hoverText);
                Assert.Contains("sq", hoverText, StringComparison.OrdinalIgnoreCase);
            }

            // 5b. hover on non-capturing closure variable shows (local), func signature, and (type) Std.Function<...>
            var (closureLine, closureCol) = FindZeroBasedPosition(mainText, "isPositive: func(Int32) -> Bool =");
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 40,
                method = "textDocument/hover",
                @params = new { textDocument = new { uri = mainUri }, position = new { line = closureLine, character = closureCol } }
            }, cts.Token);

            using (var closureHoverResp = await ReadUntilMethodOrIdAsync(client, expectedId: 40, null, cts.Token))
            {
                var closureHoverText = closureHoverResp.RootElement.GetProperty("result").GetProperty("contents").GetProperty("value").GetString();
                Assert.NotNull(closureHoverText);
                Assert.Contains("(local)", closureHoverText, StringComparison.Ordinal);
                Assert.Contains("(type) ", closureHoverText, StringComparison.Ordinal);
                Assert.Contains("Function<", closureHoverText, StringComparison.Ordinal);
            }

            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 5,
                method = "textDocument/definition",
                @params = new { textDocument = new { uri = mainUri }, position = new { line = sqLine, character = sqCol } }
            }, cts.Token);

            using (var defResp = await ReadUntilMethodOrIdAsync(client, expectedId: 5, null, cts.Token))
            {
                var defUri = defResp.RootElement.GetProperty("result").GetProperty("uri").GetString();
                Assert.NotNull(defUri);
                Assert.EndsWith("Macros.mh", defUri, StringComparison.Ordinal);
            }

            // 6. didChange -> inject error in memory, observe publishDiagnostics, then clear
            int anchorIdx = mainText.IndexOf("$sq(", StringComparison.Ordinal);
            int lineStart = mainText.LastIndexOf('\n', anchorIdx) + 1;
            int editLine = mainText[..lineStart].Count(ch => ch == '\n');

            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                method = "textDocument/didChange",
                @params = new
                {
                    textDocument = new { uri = mainUri, version = 2 },
                    contentChanges = new[]
                    {
                        new
                        {
                            range = new
                            {
                                start = new { line = editLine, character = 0 },
                                end = new { line = editLine, character = 0 }
                            },
                            text = "public struct __DupLsp;\npublic struct __DupLsp;\n"
                        }
                    }
                }
            }, cts.Token);

            using (var brokenDiag = await ReadUntilMethodOrIdAsync(client, null, "textDocument/publishDiagnostics", cts.Token, mainUri))
            {
                var diags = brokenDiag.RootElement.GetProperty("params").GetProperty("diagnostics");
                Assert.True(diags.GetArrayLength() > 0, $"Expected diagnostics after didChange, raw={brokenDiag.RootElement.GetRawText()}");
            }

            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                method = "textDocument/didChange",
                @params = new
                {
                    textDocument = new { uri = mainUri, version = 3 },
                    contentChanges = new[] { new { text = mainText } }
                }
            }, cts.Token);

            using (var cleanDiag = await ReadUntilMethodOrIdAsync(client, null, "textDocument/publishDiagnostics", cts.Token, mainUri))
            {
                var diags = cleanDiag.RootElement.GetProperty("params").GetProperty("diagnostics");
                bool hasErrors = diags.EnumerateArray().Any(d => d.GetProperty("severity").GetInt32() == 1);
                Assert.False(hasErrors, diags.ToString());
            }

            // 7. shutdown + exit
            await WriteJsonAsync(client, new { jsonrpc = "2.0", id = 6, method = "shutdown", @params = new { } }, cts.Token);
            using (var shutResp = await ReadUntilMethodOrIdAsync(client, expectedId: 6, null, cts.Token))
            {
                Assert.Equal(JsonValueKind.Null, shutResp.RootElement.GetProperty("result").ValueKind);
            }

            await WriteJsonAsync(client, new { jsonrpc = "2.0", method = "exit" }, cts.Token);
            int exitCode = await hostTask;
            Assert.Equal(0, exitCode);
        }
        finally
        {
            clientToServer.Complete();
            serverToClient.Complete();
        }
    }

    [Fact]
    public void MiryoCommandLine_LsOneShotQueries_ReturnValidJsonForIntegrationDemo()
    {
        string mainPath = GetIntegrationDemoMainPath();
        string mainText = File.ReadAllText(mainPath);
        var (line, col) = FindOneBasedPosition(mainText, "$sq(");

        using var semOut = new StringWriter();
        using var semErr = new StringWriter();
        int semExit = MiryoCommandLine.Run(["ls", "semantic-tokens", mainPath, "--json"], semOut, semErr);
        Assert.Equal(0, semExit);
        Assert.Empty(semErr.ToString());

        using var semDoc = JsonDocument.Parse(semOut.ToString());
        Assert.Equal(JsonValueKind.Array, semDoc.RootElement.ValueKind);
        Assert.True(semDoc.RootElement.GetArrayLength() > 0);

        using var hoverOut = new StringWriter();
        using var hoverErr = new StringWriter();
        int hoverExit = MiryoCommandLine.Run(["ls", "hover", mainPath, line.ToString(), col.ToString(), "--json"], hoverOut, hoverErr);
        Assert.Equal(0, hoverExit);
        Assert.Empty(hoverErr.ToString());

        using var hoverDoc = JsonDocument.Parse(hoverOut.ToString());
        Assert.Equal(JsonValueKind.Object, hoverDoc.RootElement.ValueKind);
        Assert.Contains("sq", hoverDoc.RootElement.GetProperty("displayString").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LspTransport_WriteMessageAsync_ConcurrentBurstAndCancellationNeverCorruptsFraming()
    {
        using var pipe = new BlockingPipeStream();
        var writer = new LspTransport(Stream.Null, pipe);
        var reader = new LspTransport(pipe, Stream.Null);

        int written = 0;
        var tasks = new List<Task>();
        for (int i = 0; i < 40; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource();
                if (idx % 4 == 0)
                    cts.Cancel();
                else if (idx % 4 == 1)
                    cts.CancelAfter(0);

                try
                {
                    await WriteJsonAsync(writer, new
                    {
                        jsonrpc = "2.0",
                        method = "textDocument/publishDiagnostics",
                        @params = new { uri = $"file:///tmp/test_{idx}.mh", diagnostics = Array.Empty<object>() }
                    }, cts.Token);
                    Interlocked.Increment(ref written);
                }
                catch (OperationCanceledException)
                {
                }
            }));
        }

        await Task.WhenAll(tasks);
        pipe.Complete();

        int parsed = 0;
        while (true)
        {
            using var msg = await reader.ReadMessageAsync();
            if (msg is null)
                break;

            Assert.Equal("textDocument/publishDiagnostics", msg.RootElement.GetProperty("method").GetString());
            parsed++;
        }

        Assert.Equal(written, parsed);
        Assert.True(parsed >= 20);
    }

    /// <summary>
    /// Simple in-memory blocking byte stream for in-process LSP JSON-RPC testing without external OS pipes.
    /// </summary>
    [Theory]
    [InlineData(new[] { "utf-16" }, "utf-16")]
    [InlineData(new[] { "utf-8", "utf-16" }, "utf-8")]
    [InlineData(new[] { "utf-16", "utf-8" }, "utf-8")]
    public async Task LspStdioHost_NegotiatesPositionEncoding(string[] clientEncodings, string expected)
    {
        using var clientToServer = new BlockingPipeStream();
        using var serverToClient = new BlockingPipeStream();

        var host = new LspStdioHost("0.3", mahoHome: null, _ => null, clientToServer, serverToClient);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<int> hostTask = Task.Run(() => host.RunAsync(cts.Token), cts.Token);
        var client = new LspTransport(serverToClient, clientToServer);

        try
        {
            await WriteJsonAsync(client, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    capabilities = new
                    {
                        general = new { positionEncodings = clientEncodings }
                    }
                }
            }, cts.Token);

            using var initResp = await ReadUntilMethodOrIdAsync(client, expectedId: 1, null, cts.Token);
            var caps = initResp.RootElement.GetProperty("result").GetProperty("capabilities");
            Assert.Equal(expected, caps.GetProperty("positionEncoding").GetString());

            await WriteJsonAsync(client, new { jsonrpc = "2.0", id = 2, method = "shutdown" }, cts.Token);
            using var _ = await ReadUntilMethodOrIdAsync(client, expectedId: 2, null, cts.Token);
            await WriteJsonAsync(client, new { jsonrpc = "2.0", method = "exit" }, cts.Token);
            Assert.Equal(0, await hostTask);
        }
        finally
        {
            cts.Cancel();
        }
    }

    private sealed class BlockingPipeStream : Stream
    {
        private readonly BlockingCollection<byte[]> chunks = new();
        private byte[]? current;
        private int offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Complete() => chunks.CompleteAdding();

        public override void Write(byte[] buffer, int index, int count)
        {
            if (count <= 0)
                return;
            var copy = new byte[count];
            Buffer.BlockCopy(buffer, index, copy, 0, count);
            chunks.Add(copy);
        }

        public override int Read(byte[] buffer, int index, int count)
            => ReadCore(buffer, index, count, CancellationToken.None);

        private int ReadCore(byte[] buffer, int index, int count, CancellationToken ct)
        {
            while (current is null || offset >= current.Length)
            {
                if (!chunks.TryTake(out current, Timeout.Infinite, ct))
                    return 0;
                offset = 0;
            }

            int toCopy = Math.Min(count, current.Length - offset);
            Buffer.BlockCopy(current, offset, buffer, index, toCopy);
            offset += toCopy;
            return toCopy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.Run(() => ReadCore(buffer, offset, count, cancellationToken), cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var rented = new byte[buffer.Length];
            return new ValueTask<int>(Task.Run(() =>
            {
                int read = ReadCore(rented, 0, rented.Length, cancellationToken);
                if (read > 0)
                    rented.AsSpan(0, read).CopyTo(buffer.Span);
                return read;
            }, cancellationToken));
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

