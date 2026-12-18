using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VocalStack;

internal sealed class Query
{
    private readonly List<KeyValuePair<string, string>> _items = new();

    public static Query Of() => new();

    public Query Add(string name, string? value)
    {
        if (!string.IsNullOrEmpty(value)) _items.Add(new(name, value));
        return this;
    }

    public Query Add(string name, long? value) => value is null ? this : Add(name, value.Value.ToString(CultureInfo.InvariantCulture));

    public Query Add(string name, double? value) => value is null ? this : Add(name, Num(value.Value));

    public Query Add(string name, bool? value) => value is null ? this : Add(name, value.Value ? "true" : "false");

    public Query Add(string name, DateTimeOffset? value) => value is null ? this : Add(name, VocalStackJson.Format(value.Value));

    public Query Listener(string? listenerToken, string? shareCode) => Add("listenerToken", listenerToken).Add("shareCode", shareCode);

    public bool IsEmpty => _items.Count == 0;

    public override string ToString()
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in _items)
        {
            if (sb.Length > 0) sb.Append('&');
            sb.Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
        }
        return sb.ToString();
    }

    internal static string Num(double v) => v.ToString("R", CultureInfo.InvariantCulture);
}

internal sealed class Transport : IDisposable
{
    public const string DefaultBaseUrl = "https://api.vocalstack.com";
    private static readonly TimeSpan UnavailableWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MostRetryWait = TimeSpan.FromSeconds(60);

    private readonly string? _apiKey;
    private readonly Func<CancellationToken, ValueTask<string?>>? _token;
    private readonly bool _ownsHttp;

    public Transport(VocalStackClientOptions options, HttpClient? http)
    {
        BaseUrl = (string.IsNullOrEmpty(options.BaseUrl) ? DefaultBaseUrl : options.BaseUrl!).TrimEnd('/');
        var token = options.TokenProvider;
        if (token is null && options.Token is { } fixedToken) token = _ => new ValueTask<string?>(fixedToken);
        if (!string.IsNullOrEmpty(options.ApiKey) && token is not null)
            throw new ArgumentException("VocalStack: pass ApiKey (a server) or Token (a browser or app), not both");
        _apiKey = string.IsNullOrEmpty(options.ApiKey) ? null : options.ApiKey;
        _token = token;
        ActingPrincipal = options.ActingPrincipal;
        DeviceId = options.DeviceId;
        MaxRetries = Math.Max(0, options.MaxRetries);
        ReadyDeadline = options.ReadyDeadline;
        if (http is null)
        {
            _ownsHttp = true;
            Http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.All,
            })
            {
                Timeout = options.Timeout,
            };
        }
        else
        {
            Http = http;
        }
    }

    public string BaseUrl { get; }
    public HttpClient Http { get; }
    public string? ActingPrincipal { get; }
    public string? DeviceId { get; }
    public int MaxRetries { get; }
    public TimeSpan ReadyDeadline { get; }

    public async ValueTask<string?> BearerAsync(CancellationToken ct)
    {
        if (_apiKey is not null) return _apiKey;
        return _token is null ? null : await _token(ct).ConfigureAwait(false);
    }

    public async ValueTask<Dictionary<string, string>> AuthHeadersAsync(CancellationToken ct)
    {
        var h = new Dictionary<string, string>();
        var key = await BearerAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(key)) h["authorization"] = $"Bearer {key}";
        return h;
    }

    public string Url(string path, Query? query = null)
    {
        var q = query is null || query.IsEmpty ? "" : "?" + query;
        return BaseUrl + path + q;
    }

    public string WsUrl(string path, Query? query = null)
    {
        var url = Url(path, query);
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + url.Substring(8);
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "ws://" + url.Substring(7);
        return url;
    }

    public static string Seg(string value) => Uri.EscapeDataString(value);

    public static bool Retries(int status, string code, HttpMethod method, string? idempotencyKey)
    {
        if (status == 429) return true;
        if (status != 503 || code != "unavailable") return false;
        return method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Delete || !string.IsNullOrEmpty(idempotencyKey);
    }

    public async Task<HttpResponseMessage> RawAsync(Request r, CancellationToken ct)
    {
        var attempt = 0;
        var key = r.Anonymous ? null : await BearerAsync(ct).ConfigureAwait(false);
        while (true)
        {
            using var msg = new HttpRequestMessage(r.Method, Url(r.Path, r.Query));
            msg.Headers.TryAddWithoutValidation("accept", r.Accept);
            msg.Headers.TryAddWithoutValidation("user-agent", VocalStackClient.UserAgent);
            if (r.Headers is not null)
                foreach (var (k, v) in r.Headers) msg.Headers.TryAddWithoutValidation(k, v);
            if (!string.IsNullOrEmpty(key)) msg.Headers.TryAddWithoutValidation("authorization", $"Bearer {key}");
            if (!string.IsNullOrEmpty(ActingPrincipal)) msg.Headers.TryAddWithoutValidation("x-acting-principal", ActingPrincipal);
            if (!string.IsNullOrEmpty(DeviceId)) msg.Headers.TryAddWithoutValidation("x-device-id", DeviceId);
            if (!string.IsNullOrEmpty(r.IdempotencyKey)) msg.Headers.TryAddWithoutValidation("idempotency-key", r.IdempotencyKey);
            msg.Content = r.Content?.Invoke();
            HttpResponseMessage resp;
            try
            {
                resp = await Http.SendAsync(msg, r.Stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                throw new VocalStackException("unavailable", "could not reach the VocalStack API", retryable: true, innerException: e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new VocalStackException("unavailable", "the VocalStack API did not answer in time", retryable: true, innerException: e);
            }
            var status = (int)resp.StatusCode;
            if (status < 400) return resp;
            string? body;
            try
            {
                body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                body = null;
            }
            var headers = VocalStackException.HeadersOf(resp);
            resp.Dispose();
            var err = r.OAuthErrors ? VocalStackException.FromOAuth(body, status, headers) : VocalStackException.FromEnvelope(body, status, headers);
            if (!r.NoRetry && Retries(status, err.Code, r.Method, r.IdempotencyKey) && attempt < MaxRetries)
            {
                var wait = err.RetryAfter;
                if (wait is null && err.Code == "unavailable") wait = UnavailableWait;
                if (wait is { } w && w <= MostRetryWait)
                {
                    attempt++;
                    if (w > TimeSpan.Zero) await Task.Delay(w, ct).ConfigureAwait(false);
                    continue;
                }
            }
            throw err;
        }
    }

    public async Task<JsonElement?> JsonAsync(Request r, CancellationToken ct)
    {
        using var resp = await RawAsync(r, ct).ConfigureAwait(false);
        var status = (int)resp.StatusCode;
        if (status >= 300 && status < 400)
        {
            var loc = resp.Headers.Location?.ToString();
            return JsonSerializer.SerializeToElement(new Dictionary<string, string?> { ["location"] = loc });
        }
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new VocalStackException("internal", "the API answered with a body that is not JSON", status: status, headers: VocalStackException.HeadersOf(resp), responseBody: text, innerException: e);
        }
    }

    public async Task<T> SendAsync<T>(Request r, CancellationToken ct)
    {
        var el = await JsonAsync(r, ct).ConfigureAwait(false);
        return As<T>(el);
    }

    public async Task SendAsync(Request r, CancellationToken ct) => await JsonAsync(r, ct).ConfigureAwait(false);

    public async Task<byte[]> BytesAsync(Request r, CancellationToken ct)
    {
        using var resp = await RawAsync(r with { Accept = "*/*" }, ct).ConfigureAwait(false);
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public static T As<T>(JsonElement? el)
    {
        if (el is not { } e || e.ValueKind == JsonValueKind.Null || e.ValueKind == JsonValueKind.Undefined)
        {
            if (typeof(T) == typeof(JsonElement)) return (T)(object)default(JsonElement);
            throw new VocalStackException("internal", "the API answered with no body where one was expected");
        }
        if (typeof(T) == typeof(JsonElement)) return (T)(object)e;
        try
        {
            return e.Deserialize<T>(VocalStackJson.Options) ?? throw new VocalStackException("internal", "the API answered with an empty body");
        }
        catch (JsonException ex)
        {
            throw new VocalStackException("internal", $"the API answered with a body this SDK cannot read: {ex.Message}", innerException: ex);
        }
    }

    public static List<T> Items<T>(JsonElement? el, string key)
    {
        var list = new List<T>();
        if (el is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var x in arr.EnumerateArray()) list.Add(As<T>(x));
        return list;
    }

    public async Task<List<T>> AllPagesAsync<T>(Func<string?, Request> page, string key, CancellationToken ct)
    {
        var all = new List<T>();
        string? cursor = null;
        while (true)
        {
            var data = await JsonAsync(page(cursor), ct).ConfigureAwait(false);
            all.AddRange(Items<T>(data, key));
            cursor = data is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("nextCursor", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (string.IsNullOrEmpty(cursor)) return all;
        }
    }

    public static Func<HttpContent> JsonBody<T>(T body) => () =>
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, VocalStackJson.Options));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    };

    public void Dispose()
    {
        if (_ownsHttp) Http.Dispose();
    }
}

internal sealed record Request(HttpMethod Method, string Path)
{
    public Query? Query { get; init; }
    public Func<HttpContent>? Content { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public string? IdempotencyKey { get; init; }
    public bool Anonymous { get; init; }
    public bool NoRetry { get; init; }
    public bool OAuthErrors { get; init; }
    public bool Stream { get; init; }
    public string Accept { get; init; } = "application/json";

    public static Request Get(string path, Query? query = null) => new(HttpMethod.Get, path) { Query = query };
    public static Request Delete(string path, Query? query = null) => new(HttpMethod.Delete, path) { Query = query };
    public static Request Post(string path) => new(HttpMethod.Post, path);
    public static Request Post<T>(string path, T body) => new(HttpMethod.Post, path) { Content = Transport.JsonBody(body) };
    public static Request Put<T>(string path, T body) => new(HttpMethod.Put, path) { Content = Transport.JsonBody(body) };
    public static Request Put(string path) => new(HttpMethod.Put, path);
    public static Request Patch<T>(string path, T body) => new(HttpMethod.Patch, path) { Content = Transport.JsonBody(body) };
}
