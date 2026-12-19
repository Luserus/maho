using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Maho.Server;

/// <summary>
/// Binary-safe LSP 3.17 JSON-RPC 2.0 transport using <c>Content-Length</c> header framing over streams.
/// </summary>
public sealed class LspTransport
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Stream input;
    private readonly Stream output;
    private readonly SemaphoreSlim writeLock = new(1, 1);

    /// <summary>Initializes an LSP transport framing JSON-RPC messages over <paramref name="input"/> and <paramref name="output"/>.</summary>
    public LspTransport(Stream input, Stream output)
    {
        this.input = input ?? throw new ArgumentNullException(nameof(input));
        this.output = output ?? throw new ArgumentNullException(nameof(output));
    }

    /// <summary>Reads one framed JSON-RPC message, returning <see langword="null"/> on EOF.</summary>
    public async Task<JsonDocument?> ReadMessageAsync(CancellationToken cancellationToken = default)
    {
        int? contentLength = null;

        while (true)
        {
            string? headerLine = await ReadAsciiLineAsync(cancellationToken).ConfigureAwait(false);
            if (headerLine is null)
                return null;

            if (headerLine.Length == 0)
            {
                if (contentLength.HasValue)
                    break;
                continue;
            }

            int colon = headerLine.IndexOf(':');
            if (colon > 0)
            {
                string name = headerLine[..colon].Trim();
                string value = headerLine[(colon + 1)..].Trim();
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int len) &&
                    len >= 0)
                {
                    contentLength = len;
                }
            }
        }

        byte[] payload = new byte[contentLength.Value];
        int offset = 0;
        while (offset < payload.Length)
        {
            int read = await input.ReadAsync(payload.AsMemory(offset, payload.Length - offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return null;
            offset += read;
        }

        return JsonDocument.Parse(payload);
    }

    /// <summary>Writes one framed JSON-RPC payload thread-safely without reflection.</summary>
    public async Task WriteMessageAsync(JsonNode payload, CancellationToken cancellationToken = default)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, LspJsonContext.Default.JsonNode);
        byte[] headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {jsonBytes.Length}\r\n\r\n");
        byte[] frame = new byte[headerBytes.Length + jsonBytes.Length];
        Buffer.BlockCopy(headerBytes, 0, frame, 0, headerBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, frame, headerBytes.Length, jsonBytes.Length);

        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Never pass a caller cancellation token into the stream write itself so a canceled debounce
            // cannot abort after emitting Content-Length and corrupt subsequent LSP framing.
            await output.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    /// <summary>Reads one CRLF/LF-terminated ASCII header line from <see cref="input"/>, returning <see langword="null"/> at EOF.</summary>
    private async Task<string?> ReadAsciiLineAsync(CancellationToken cancellationToken)
    {
        var bytes = new MemoryStream(64);
        byte[] single = new byte[1];
        bool sawAny = false;

        while (true)
        {
            int n = await input.ReadAsync(single.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                if (!sawAny)
                    return null;
                break;
            }

            sawAny = true;
            byte b = single[0];
            if (b == (byte)'\n')
                break;
            if (b != (byte)'\r')
                bytes.WriteByte(b);
        }

        return Encoding.ASCII.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
    }
}

