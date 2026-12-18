using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VocalStack;

internal static class WebSocketOpener
{
    private const string Guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MostBodyBytes = 64 * 1024;

    public static TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(20);

    public static async Task<WebSocket> OpenAsync(
        HttpClient http,
        string url,
        IReadOnlyDictionary<string, string>? headers,
        TimeSpan timeout,
        CancellationToken ct)
    {
        Uri uri;
        try
        {
            uri = new Uri(url);
        }
        catch (UriFormatException e)
        {
            throw new VocalStackException("engine_unavailable", $"connect failed: {e.Message}", retryable: false, innerException: e);
        }
        var scheme = uri.Scheme.ToLowerInvariant() switch
        {
            "ws" => "http",
            "wss" => "https",
            "http" => "http",
            "https" => "https",
            _ => throw new VocalStackException("engine_unavailable", $"connect failed: {url} is not a WebSocket address", retryable: false),
        };
        var target = new UriBuilder(uri) { Scheme = scheme, Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
        var keyBytes = new byte[16];
        RandomNumberGenerator.Fill(keyBytes);
        var key = Convert.ToBase64String(keyBytes);
        using var request = new HttpRequestMessage(HttpMethod.Get, target)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
        request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        request.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
        request.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", key);
        request.Headers.TryAddWithoutValidation("User-Agent", VocalStackClient.UserAgent);
        if (headers is not null)
            foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException e)
        {
            throw new VocalStackException("capacity_exceeded", $"the upgrade was not answered within {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s", retryable: true, innerException: e);
        }
        catch (HttpRequestException e)
        {
            throw new VocalStackException("engine_unavailable", $"connect failed: {e.Message}", retryable: true, innerException: e) { Unanswered = true };
        }
        catch (IOException e)
        {
            throw new VocalStackException("engine_unavailable", $"connect failed: {e.Message}", retryable: true, innerException: e) { Unanswered = true };
        }
        catch (SocketException e)
        {
            throw new VocalStackException("engine_unavailable", $"connect failed: {e.Message}", retryable: true, innerException: e) { Unanswered = true };
        }

        if (response.StatusCode != HttpStatusCode.SwitchingProtocols)
        {
            using (response)
            {
                var status = (int)response.StatusCode;
                string? body = null;
                try
                {
                    var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
                    body = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, MostBodyBytes));
                }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                }
                var refused = Refused(status, body, VocalStackException.HeadersOf(response));
                TimeSpan? asked = null;
                if (status == 503 && response.Headers.TryGetValues("Retry-After", out var ra))
                {
                    var v = ra.FirstOrDefault();
                    if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && !double.IsNaN(s) && !double.IsInfinity(s))
                        asked = TimeSpan.FromSeconds(Math.Max(0, s));
                }
                throw VocalStackException.Copy(refused, answered: true, askedWait: asked);
            }
        }

        var accept = response.Headers.TryGetValues("Sec-WebSocket-Accept", out var acc) ? acc.FirstOrDefault() : null;
        var expected = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + Guid)));
        if (accept != expected)
        {
            response.Dispose();
            throw new VocalStackException("engine_unavailable", "connect failed: the server's WebSocket handshake did not match", retryable: true) { Unanswered = true };
        }
        Stream stream;
        try
        {
            stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            response.Dispose();
            throw new VocalStackException("engine_unavailable", $"connect failed: {e.Message}", retryable: true, innerException: e) { Unanswered = true };
        }
        return WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = false,
            KeepAliveInterval = KeepAlive,
        });
    }

    public static VocalStackException Refused(int status, string? body, IReadOnlyDictionary<string, string>? headers)
    {
        var parsed = VocalStackException.Parse(body);
        var ours = parsed is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String;
        if (status == 503)
        {
            if (ours && parsed!.Value.GetProperty("code").GetString() == "unavailable")
                return VocalStackException.FromEnvelope(body, status, headers);
            return VocalStackException.CapacityExceeded("stream host answered 503 (fleet saturated)");
        }
        if ((status == 502 || status == 504) && !ours)
            return VocalStackException.CapacityExceeded($"stream host answered {status.ToString(CultureInfo.InvariantCulture)} (no engine answered in time)");
        return VocalStackException.FromEnvelope(body, status, headers);
    }
}
