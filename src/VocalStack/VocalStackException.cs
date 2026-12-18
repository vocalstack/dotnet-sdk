using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace VocalStack;

public class VocalStackException : Exception
{
    public VocalStackException(
        string code,
        string message,
        bool retryable = false,
        int? status = null,
        JsonElement? details = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string? responseBody = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Retryable = retryable;
        Status = status;
        Details = details;
        Headers = headers;
        ResponseBody = responseBody;
    }

    public string Code { get; }

    public bool Retryable { get; }

    public int? Status { get; }

    public JsonElement? Details { get; }

    public IReadOnlyDictionary<string, string>? Headers { get; }

    public string? ResponseBody { get; }

    internal bool Answered { get; init; }

    internal bool Unanswered { get; init; }

    internal TimeSpan? AskedWait { get; init; }

    internal bool RestartClose { get; init; }

    internal long? RestartTaken { get; init; }

    public TimeSpan? RetryAfter
    {
        get
        {
            if (Headers is null || !Headers.TryGetValue("retry-after", out var v) || string.IsNullOrWhiteSpace(v)) return null;
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
                return s < 0 || double.IsNaN(s) || double.IsInfinity(s) ? null : TimeSpan.FromSeconds(s);
            if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            {
                var wait = at - DateTimeOffset.UtcNow;
                return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
            }
            return null;
        }
    }

    public override string ToString() =>
        $"VocalStackException(Code={Code}, Status={Status?.ToString(CultureInfo.InvariantCulture) ?? "none"}, Retryable={Retryable}): {Message}";

    internal static VocalStackException CapacityExceeded(string message) =>
        new("capacity_exceeded", message, retryable: true);

    internal static IReadOnlyDictionary<string, string> HeadersOf(HttpResponseMessage response)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Add(all, response.Headers);
        Add(all, response.Content.Headers);
        return all;
    }

    private static void Add(Dictionary<string, string> into, HttpHeaders headers)
    {
        foreach (var h in headers) into[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
    }

    internal static VocalStackException FromEnvelope(string? body, int? status, IReadOnlyDictionary<string, string>? headers)
    {
        var parsed = Parse(body);
        if (parsed is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
        {
            var c = code.GetString()!;
            var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : c;
            var retryable = false;
            JsonElement? details = null;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                retryable = data.TryGetProperty("retryable", out var r) && r.ValueKind == JsonValueKind.True;
                if (data.TryGetProperty("details", out var d) && d.ValueKind != JsonValueKind.Null) details = d.Clone();
            }
            return new VocalStackException(c, message, retryable, status, details, headers, body);
        }
        return new VocalStackException("internal", $"unexpected error (status {status?.ToString(CultureInfo.InvariantCulture) ?? "none"})", false, status, null, headers, body);
    }

    internal static VocalStackException FromOAuth(string? body, int? status, IReadOnlyDictionary<string, string>? headers)
    {
        var parsed = Parse(body);
        if (status == 400 && parsed is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
        {
            var code = e.GetString()!;
            var message = root.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() is { Length: > 0 } text ? text : code;
            return new VocalStackException(code, message, false, status, null, headers, body);
        }
        return FromEnvelope(body, status, headers);
    }

    internal static JsonElement? Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static VocalStackException EngineLost(int? closeCode = null)
    {
        var how = closeCode is int c and not 0 ? $" (close {c.ToString(CultureInfo.InvariantCulture)})" : "";
        return new VocalStackException(
            "engine_lost",
            $"The connection to the transcription engine closed before the realtime session finished{how}; open a new realtime session to continue.",
            retryable: true);
    }

    internal static VocalStackException Copy(VocalStackException e, bool answered = false, bool unanswered = false, TimeSpan? askedWait = null, bool restartClose = false, long? restartTaken = null) =>
        new(e.Code, e.Message, e.Retryable, e.Status, e.Details, e.Headers, e.ResponseBody, e.InnerException)
        {
            Answered = answered,
            Unanswered = unanswered,
            AskedWait = askedWait,
            RestartClose = restartClose,
            RestartTaken = restartTaken,
        };

    internal static string Lines(IEnumerable<string> parts) => string.Join(", ", parts.Where(p => p.Length > 0));
}
