using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VocalStack;

public sealed class EventSocket : IAsyncEnumerable<JsonElement>, IAsyncDisposable, IDisposable
{
    private readonly WebSocket _ws;
    private readonly SemaphoreSlim _send = new(1, 1);

    private EventSocket(WebSocket ws) => _ws = ws;

    public WebSocketState State => _ws.State;

    public WebSocketCloseStatus? CloseStatus => _ws.CloseStatus;

    public string? CloseReason => _ws.CloseStatusDescription;

    internal static async Task<EventSocket> OpenAsync(HttpClient http, string url, IReadOnlyDictionary<string, string>? headers, TimeSpan timeout, CancellationToken ct) =>
        new(await WebSocketOpener.OpenAsync(http, url, headers, timeout, ct).ConfigureAwait(false));

    public async Task SendAsync(object frame, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, VocalStackJson.Options);
        await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _send.Release();
        }
    }

    public async Task<EventMessage?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            ValueWebSocketReceiveResult r;
            try
            {
                r = await _ws.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is WebSocketException or IOException)
            {
                return null;
            }
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (!r.EndOfMessage) continue;
            if (r.MessageType == WebSocketMessageType.Binary) return new EventMessage(null, ms.ToArray());
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            try
            {
                using var doc = JsonDocument.Parse(text);
                return new EventMessage(doc.RootElement.Clone(), null);
            }
            catch (JsonException)
            {
                ms.SetLength(0);
            }
        }
    }

    public async IAsyncEnumerator<JsonElement> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var m = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
            if (m is null) yield break;
            if (m.Json is { } json) yield return json;
        }
    }

    public async Task CloseAsync()
    {
        try
        {
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var c = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", c.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is WebSocketException or IOException or OperationCanceledException)
        {
        }
        finally
        {
            _ws.Abort();
            _ws.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    public void Dispose() => CloseAsync().GetAwaiter().GetResult();
}

public sealed record EventMessage(JsonElement? Json, byte[]? Binary);
