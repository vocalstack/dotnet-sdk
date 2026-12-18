using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace VocalStack;

public sealed record ConnectToken
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; init; } = "";

    [JsonPropertyName("token_type")]
    public string TokenType { get; init; } = "";

    [JsonPropertyName("key_id")]
    public string? KeyId { get; init; }

    [JsonPropertyName("scope")]
    public string? Scope { get; init; }

    [JsonPropertyName("reach")]
    public string? Reach { get; init; }

    [JsonPropertyName("account")]
    public JsonElement? Account { get; init; }

    [JsonPropertyName("workspace")]
    public JsonElement? Workspace { get; init; }

    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record MediaToken
{
    [JsonPropertyName("token")]
    public string Token { get; init; } = "";

    [JsonPropertyName("expiresAt")]
    public DateTimeOffset ExpiresAt { get; init; }

    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record TranslationResult
{
    [JsonPropertyName("lang")]
    public string Lang { get; init; } = "";

    [JsonPropertyName("translations")]
    public IReadOnlyDictionary<string, string> Translations { get; init; } = new Dictionary<string, string>();

    [JsonExtensionData]
    public IDictionary<string, JsonElement>? ExtensionData { get; init; }
}

public sealed record VoiceRequest
{
    [JsonPropertyName("langs")]
    public IReadOnlyList<string> Langs { get; init; } = [];

    [JsonPropertyName("consent")]
    public bool? Consent { get; init; }

    [JsonPropertyName("voices")]
    public string? Voices { get; init; }

    [JsonPropertyName("near")]
    public long? Near { get; init; }

    [JsonPropertyName("whenFinished")]
    public bool? WhenFinished { get; init; }
}

public sealed class FileInput
{
    private readonly string? _path;
    private readonly byte[]? _bytes;
    private readonly Stream? _stream;

    private FileInput(string name, string? path, byte[]? bytes, Stream? stream, string? contentType)
    {
        Name = name;
        _path = path;
        _bytes = bytes;
        _stream = stream;
        ContentType = contentType;
    }

    public string Name { get; }

    public string? ContentType { get; }

    public static FileInput FromPath(string path, string? name = null, string? contentType = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return new FileInput(name ?? System.IO.Path.GetFileName(path), path, null, null, contentType);
    }

    public static FileInput FromBytes(byte[] bytes, string name = "upload", string? contentType = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new FileInput(name, null, bytes, null, contentType);
    }

    public static FileInput FromStream(Stream stream, string name = "upload", string? contentType = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new FileInput(name, null, null, stream, contentType);
    }

    public static implicit operator FileInput(FileInfo file) => FromPath(file.FullName);

    internal string? Path => _path;

    internal long? Length
    {
        get
        {
            if (_bytes is not null) return _bytes.LongLength;
            if (_path is not null) return new FileInfo(_path).Length;
            return _stream is { CanSeek: true } s ? s.Length - s.Position : null;
        }
    }

    internal async Task<byte[]> ReadAllAsync(CancellationToken ct)
    {
        if (_bytes is not null) return _bytes;
        if (_path is not null) return await File.ReadAllBytesAsync(_path, ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        await _stream!.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    internal async Task<byte[]> ReadRangeAsync(long start, int count, CancellationToken ct)
    {
        if (_bytes is not null)
        {
            var n = (int)Math.Max(0, Math.Min(count, _bytes.LongLength - start));
            var part = new byte[n];
            Buffer.BlockCopy(_bytes, (int)start, part, 0, n);
            return part;
        }
        if (_path is null) throw new InvalidOperationException("only a path or bytes can be read a part at a time");
        await using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, true);
        fs.Seek(start, SeekOrigin.Begin);
        var buf = new byte[count];
        var got = 0;
        while (got < count)
        {
            var r = await fs.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false);
            if (r == 0) break;
            got += r;
        }
        if (got < count) Array.Resize(ref buf, got);
        return buf;
    }

    internal static ByteArrayContent Part(byte[] data, string? contentType)
    {
        var c = new ByteArrayContent(data);
        c.Headers.ContentType = new MediaTypeHeaderValue(contentType ?? "application/octet-stream");
        return c;
    }
}
