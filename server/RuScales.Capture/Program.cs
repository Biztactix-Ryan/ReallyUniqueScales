// First-contact capture listener for the CF577 scale (docs/protocol.md §7.1, stage A1).
//
// We don't know what the scale speaks over WiFi yet, so this answers connections on whatever ports it tries
// and records everything: the TLS ClientHello (including whether our certificate is accepted), or the HTTP
// request line, headers and body. Every connection is written to a JSONL log plus a raw byte dump, so a
// capture can be replayed and diffed later.
//
//   dotnet run --project server/RuScales.Capture -- --ports 8080,8443 --out ./captures
//
// Point the scale here by giving it this host's name during WiFi setup, or by pointing its configured
// hostname at this machine with a static DNS entry on the AP.

using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RuScales.Capture;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var options = CaptureOptions.Parse(args);
        if (options is null)
            return 2;

        Directory.CreateDirectory(options.OutputDirectory);
        using var log = new CaptureLog(options.OutputDirectory);
        using var certificate = options.LoadOrCreateCertificate(log);

        using var stopping = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopping.Cancel(); };

        var listeners = options.Ports
            .Select(port => ListenAsync(port, options, certificate, log, stopping.Token))
            .ToArray();

        Console.WriteLine($"capturing on ports {string.Join(", ", options.Ports)}; log: {log.Path}");
        Console.WriteLine("Ctrl-C to stop");
        try
        {
            await Task.WhenAll(listeners);
        }
        catch (OperationCanceledException)
        {
            // expected on Ctrl-C
        }
        Console.WriteLine($"\n{log.ConnectionCount} connection(s) recorded in {options.OutputDirectory}");
        return 0;
    }

    private static async Task ListenAsync(int port, CaptureOptions options, X509Certificate2? certificate,
        CaptureLog log, CancellationToken token)
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
        }
        catch (SocketException e)
        {
            // Ports under 1024 need privileges; say so rather than dying silently.
            Console.Error.WriteLine($"port {port}: cannot listen ({e.SocketErrorCode}). " +
                                    "Ports below 1024 need root, a capability, or a redirect.");
            return;
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                _ = Task.Run(() => new Connection(client, port, options, certificate, log).HandleAsync(token), token);
            }
        }
        finally
        {
            listener.Stop();
        }
    }
}

public sealed class CaptureOptions
{
    public required int[] Ports { get; init; }
    public required string OutputDirectory { get; init; }
    public required bool OfferTls { get; init; }
    public string? CertificatePath { get; init; }
    public string? CertificatePassword { get; init; }
    public required string HostName { get; init; }
    public required int ResponseStatus { get; init; }

    public static CaptureOptions? Parse(string[] args)
    {
        var ports = new[] { 80, 443, 8080, 8883, 1883 };
        var output = "./captures";
        var tls = true;
        string? certPath = null, certPassword = null;
        var host = "scale.local";
        var status = 200;

        for (var i = 0; i < args.Length; i++)
        {
            try
            {
                string Next(string name) =>
                    i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{name} needs a value");
                switch (args[i])
                {
                    case "--ports":
                        ports = Next("--ports").Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(p => int.Parse(p.Trim())).ToArray();
                        break;
                    case "--out": output = Next("--out"); break;
                    case "--cert": certPath = Next("--cert"); break;
                    case "--cert-password": certPassword = Next("--cert-password"); break;
                    case "--host": host = Next("--host"); break;
                    case "--status": status = int.Parse(Next("--status")); break;
                    case "--no-tls": tls = false; break;
                    case "-h":
                    case "--help":
                        PrintUsage();
                        return null;
                    default:
                        Console.Error.WriteLine($"unknown argument: {args[i]}");
                        PrintUsage();
                        return null;
                }
            }
            catch (Exception e) when (e is ArgumentException or FormatException)
            {
                Console.Error.WriteLine(e.Message);
                return null;
            }
        }

        return new CaptureOptions
        {
            Ports = ports,
            OutputDirectory = output,
            OfferTls = tls,
            CertificatePath = certPath,
            CertificatePassword = certPassword,
            HostName = host,
            ResponseStatus = status,
        };
    }

    private static void PrintUsage() => Console.Error.WriteLine("""
        usage: RuScales.Capture [options]
          --ports 80,443,...   ports to listen on (default 80,443,8080,8883,1883)
          --out DIR            capture directory (default ./captures)
          --cert FILE.pfx      certificate to present for TLS (default: self-signed, to test validation)
          --cert-password PW   password for --cert
          --host NAME          subject name for the generated self-signed certificate
          --status N           HTTP status to answer with (default 200)
          --no-tls             never attempt a TLS handshake; log the raw bytes instead
        """);

    /// <summary>A self-signed certificate is deliberate: if the scale accepts it, it isn't validating.</summary>
    public X509Certificate2? LoadOrCreateCertificate(CaptureLog log)
    {
        if (!OfferTls)
            return null;
        if (CertificatePath is not null)
        {
            var loaded = X509CertificateLoader.LoadPkcs12FromFile(CertificatePath, CertificatePassword);
            log.Note($"TLS certificate loaded from {CertificatePath}: subject {loaded.Subject}");
            return loaded;
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={HostName}", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        var sans = new SubjectAlternativeNameBuilder();
        sans.AddDnsName(HostName);
        request.CertificateExtensions.Add(sans.Build());
        var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        log.Note($"TLS certificate self-signed for CN={HostName} (acceptance means the client does not validate)");
        // On Linux the private key must survive an export/import round trip for SslStream to use it.
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), (string?)null);
    }
}

public sealed class Connection(TcpClient client, int port, CaptureOptions options, X509Certificate2? certificate,
    CaptureLog log)
{
    private const int MaxBody = 1 << 20;

    public async Task HandleAsync(CancellationToken token)
    {
        var id = log.NextId();
        var peer = client.Client.RemoteEndPoint?.ToString() ?? "?";
        var record = new ConnectionRecord { Id = id, Port = port, Peer = peer, At = DateTimeOffset.UtcNow };
        try
        {
            using var _ = client;
            var stream = client.GetStream();

            var peek = new byte[8];
            var peeked = await ReadSomeAsync(stream, peek, token);
            if (peeked == 0)
            {
                record.Kind = "empty";
                return;
            }

            var isTls = peek[0] == 0x16 && peeked >= 3 && peek[1] == 0x03;
            record.Kind = isTls ? "tls" : "plain";
            if (isTls)
                await HandleTlsAsync(stream, peek.AsSpan(0, peeked).ToArray(), record, token);
            else
                await ReadRequestAsync(stream, peek.AsSpan(0, peeked).ToArray(), record, token);
        }
        catch (Exception e)
        {
            record.Error = $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            log.Write(record);
            Console.WriteLine($"[{record.Id}] :{record.Port} {record.Peer} {record.Kind}" +
                              (record.Sni is null ? "" : $" sni={record.Sni}") +
                              (record.RequestLine is null ? "" : $" {record.RequestLine}") +
                              (record.Error is null ? "" : $" !! {record.Error}"));
        }
    }

    private async Task HandleTlsAsync(NetworkStream stream, byte[] alreadyRead, ConnectionRecord record,
        CancellationToken token)
    {
        record.TlsVersionBytes = $"0x{alreadyRead[1]:x2}{alreadyRead[2]:x2}";

        if (certificate is null)
        {
            // --no-tls: just drain and dump, so the full ClientHello (with its SNI) lands in the raw file.
            await ReadRequestAsync(stream, alreadyRead, record, token, respond: false);
            record.Sni = TlsClientHello.ReadServerName(record.LastBytes ?? alreadyRead);
            record.Note = "TLS offered but --no-tls set; only the ClientHello was captured";
            return;
        }

        // Replay the bytes we peeked, then let SslStream drive the handshake.
        var replay = new PrefixedStream(stream, alreadyRead);
        await using var ssl = new SslStream(replay, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.None, // let the OS negotiate
            }, token);
        }
        catch (Exception e)
        {
            // This is itself a finding: the client rejected our certificate, so it does validate.
            record.TlsHandshake = "failed";
            record.Error = $"TLS handshake failed ({e.GetType().Name}: {e.Message})";
            return;
        }

        record.TlsHandshake = "ok";
        record.Note = "client accepted a self-signed certificate: it does not validate";
        record.TlsProtocol = ssl.SslProtocol.ToString();
        await ReadRequestAsync(ssl, [], record, token);
    }

    /// <summary>Reads what the client sends; answers as HTTP if it looks like HTTP, so the exchange continues.</summary>
    private async Task ReadRequestAsync(Stream stream, byte[] alreadyRead, ConnectionRecord record,
        CancellationToken token, bool respond = true)
    {
        var buffer = new MemoryStream();
        buffer.Write(alreadyRead);

        var chunk = new byte[8192];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && buffer.Length < MaxBody)
        {
            if (LooksComplete(buffer, out var expectedTotal) && buffer.Length >= expectedTotal)
                break;
            int read;
            try
            {
                read = await stream.ReadAsync(chunk, token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                break;
            }
            if (read == 0)
                break;
            buffer.Write(chunk, 0, read);
        }

        var bytes = buffer.ToArray();
        record.Bytes = bytes.Length;
        record.LastBytes = bytes;
        log.WriteRaw(record.Id, record.Kind == "tls" ? "tls-stream" : "request", bytes);
        if (bytes.Length == 0)
            return;

        var text = Encoding.Latin1.GetString(bytes);
        var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var firstLineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
        if (firstLineEnd > 0 && IsHttpRequestLine(text[..firstLineEnd]))
        {
            record.RequestLine = text[..firstLineEnd];
            record.Headers = headerEnd > 0
                ? text[(firstLineEnd + 2)..headerEnd].Split("\r\n", StringSplitOptions.RemoveEmptyEntries).ToList()
                : [];
            if (headerEnd > 0 && headerEnd + 4 < text.Length)
                record.BodyPreview = Preview(bytes.AsSpan(headerEnd + 4));
            if (respond)
                await WriteHttpResponseAsync(stream, token);
        }
        else
        {
            record.Kind = record.Kind == "tls" ? "tls+binary" : "binary";
            record.BodyPreview = Preview(bytes);
            record.Hex = Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 256)));
        }
    }

    private static bool IsHttpRequestLine(string line) =>
        line.EndsWith(" HTTP/1.1", StringComparison.Ordinal) ||
        line.EndsWith(" HTTP/1.0", StringComparison.Ordinal);

    /// <summary>True once headers are in; sets the total size implied by Content-Length.</summary>
    private static bool LooksComplete(MemoryStream buffer, out long expectedTotal)
    {
        expectedTotal = long.MaxValue;
        var text = Encoding.Latin1.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headerEnd < 0)
            return false;
        var length = 0L;
        foreach (var line in text[..headerEnd].Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(line[15..].Trim(), out var parsed))
                length = parsed;
        }
        expectedTotal = headerEnd + 4 + length;
        return true;
    }

    private async Task WriteHttpResponseAsync(Stream stream, CancellationToken token)
    {
        var body = """{"code":0,"msg":"ok","data":null}"""u8.ToArray();
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {options.ResponseStatus} OK\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(head, token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    private static string Preview(ReadOnlySpan<byte> bytes)
    {
        var take = Math.Min(bytes.Length, 512);
        var sb = new StringBuilder(take);
        foreach (var b in bytes[..take])
            sb.Append(b is >= 0x20 and < 0x7f ? (char)b : '.');
        return sb.ToString();
    }

    private static async Task<int> ReadSomeAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        try
        {
            return await stream.ReadAsync(buffer, token).AsTask().WaitAsync(TimeSpan.FromSeconds(15), token);
        }
        catch (Exception e) when (e is TimeoutException or IOException)
        {
            return 0;
        }
    }
}

/// <summary>Lets SslStream re-read bytes we already consumed while sniffing the ClientHello.</summary>
public sealed class PrefixedStream(Stream inner, byte[] prefix) : Stream
{
    private int _offset;

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_offset < prefix.Length)
        {
            var take = Math.Min(count, prefix.Length - _offset);
            Array.Copy(prefix, _offset, buffer, offset, take);
            _offset += take;
            return take;
        }
        return inner.Read(buffer, offset, count);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (_offset < prefix.Length)
        {
            var take = Math.Min(buffer.Length, prefix.Length - _offset);
            prefix.AsMemory(_offset, take).CopyTo(buffer);
            _offset += take;
            return take;
        }
        return await inner.ReadAsync(buffer, token);
    }

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) =>
        inner.WriteAsync(buffer, token);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Minimal TLS ClientHello parsing: we only want the SNI, to learn which host it asked for.</summary>
public static class TlsClientHello
{
    public static string? ReadServerName(ReadOnlySpan<byte> record)
    {
        try
        {
            if (record.Length < 45 || record[0] != 0x16)
                return null;
            var body = record[5..];
            if (body[0] != 0x01)
                return null;
            var offset = 4 + 2 + 32; // handshake header, client version, random
            offset += 1 + body[offset]; // session id
            var cipherLength = BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
            offset += 2 + cipherLength;
            offset += 1 + body[offset]; // compression methods
            if (offset + 2 > body.Length)
                return null;
            var extensionsLength = BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
            offset += 2;
            var end = Math.Min(offset + extensionsLength, body.Length);
            while (offset + 4 <= end)
            {
                var type = BinaryPrimitives.ReadUInt16BigEndian(body[offset..]);
                var length = BinaryPrimitives.ReadUInt16BigEndian(body[(offset + 2)..]);
                offset += 4;
                if (type == 0 && offset + 5 <= body.Length)
                {
                    var nameLength = BinaryPrimitives.ReadUInt16BigEndian(body[(offset + 3)..]);
                    var available = Math.Min(nameLength, body.Length - offset - 5);
                    return available <= 0 ? null : Encoding.ASCII.GetString(body.Slice(offset + 5, available));
                }
                offset += length;
            }
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            // Truncated or unexpected: the raw dump is the fallback.
        }
        return null;
    }
}

public sealed class CaptureLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly string _directory;
    private readonly Lock _gate = new();
    private int _id;

    public CaptureLog(string directory)
    {
        _directory = directory;
        Path = System.IO.Path.Combine(directory, $"capture-{DateTime.UtcNow:yyyyMMddTHHmmssZ}.jsonl");
        _writer = new StreamWriter(Path, append: true) { AutoFlush = true };
    }

    public string Path { get; }
    public int ConnectionCount => _id;

    public int NextId()
    {
        lock (_gate)
            return ++_id;
    }

    public void Note(string message)
    {
        Console.WriteLine(message);
        lock (_gate)
            _writer.WriteLine(JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow, note = message }));
    }

    public void Write(ConnectionRecord record)
    {
        lock (_gate)
            _writer.WriteLine(JsonSerializer.Serialize(record, JsonOptions));
    }

    public void WriteRaw(int id, string label, byte[] bytes)
    {
        if (bytes.Length == 0)
            return;
        File.WriteAllBytes(System.IO.Path.Combine(_directory, $"{id:D4}-{label}.bin"), bytes);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public void Dispose() => _writer.Dispose();
}

public sealed class ConnectionRecord
{
    public int Id { get; set; }
    public int Port { get; set; }
    public string? Peer { get; set; }
    public DateTimeOffset At { get; set; }
    public string? Kind { get; set; }
    public string? Sni { get; set; }
    public string? TlsVersionBytes { get; set; }
    public string? TlsHandshake { get; set; }
    public string? TlsProtocol { get; set; }
    public string? RequestLine { get; set; }
    public List<string>? Headers { get; set; }
    public string? BodyPreview { get; set; }
    public string? Hex { get; set; }
    public int Bytes { get; set; }
    public string? Note { get; set; }
    public string? Error { get; set; }

    /// <summary>Not serialised; kept so the TLS path can re-parse the ClientHello it just drained.</summary>
    [JsonIgnore]
    public byte[]? LastBytes { get; set; }
}
