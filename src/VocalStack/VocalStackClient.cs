using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace VocalStack;

public sealed class VocalStackClientOptions
{
    public string? BaseUrl { get; set; }

    public string? ApiKey { get; set; }

    public string? Token { get; set; }

    public Func<CancellationToken, ValueTask<string?>>? TokenProvider { get; set; }

    public string? ActingPrincipal { get; set; }

    public string? DeviceId { get; set; }

    public int MaxRetries { get; set; } = 2;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(300);

    public TimeSpan ReadyDeadline { get; set; } = RealtimeSession.DefaultReadyDeadline;
}

public sealed class VocalStackClient : IDisposable, IAsyncDisposable
{
    public const string DefaultBaseUrl = Transport.DefaultBaseUrl;

    public static string Version { get; } = typeof(VocalStackClient).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";

    internal static string UserAgent { get; } = $"vocalstack-dotnet/{Version}";

    private readonly Transport _t;

    public VocalStackClient(string apiKey)
        : this(new VocalStackClientOptions { ApiKey = apiKey })
    {
    }

    public VocalStackClient(VocalStackClientOptions options)
        : this(null, options)
    {
    }

    public VocalStackClient(HttpClient? httpClient, VocalStackClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _t = new Transport(options, httpClient);
        Realtime = new RealtimeResource(_t);
        Broadcasts = new BroadcastsResource(_t);
        Transcriptions = new TranscriptionsResource(_t);
        Uploads = new UploadsResource(_t);
        Corrections = new CorrectionsResource(_t);
        ShareLinks = new ShareLinksResource(_t);
        Tags = new TagsResource(_t);
        Notion = new NotionResource(_t);
        MetadataFields = new MetadataFieldsResource(_t);
        Speakers = new SpeakersResource(_t);
        SpeakerInvites = new SpeakerInvitesResource(_t);
        Voices = new VoicesResource(_t);
        Search = new SearchResource(_t);
        Support = new SupportResource(_t);
        Me = new MeResource(_t);
        Connect = new ConnectResource(_t);
        Billing = new BillingResource(_t);
        Languages = new LanguagesResource(_t);
        Rtmp = new RtmpResource(_t);
        Events = new EventsResource(_t);
        Meta = new MetaResource(_t);
    }

    public string BaseUrl => _t.BaseUrl;

    public RealtimeResource Realtime { get; }
    public BroadcastsResource Broadcasts { get; }
    public TranscriptionsResource Transcriptions { get; }
    public UploadsResource Uploads { get; }
    public CorrectionsResource Corrections { get; }
    public ShareLinksResource ShareLinks { get; }
    public TagsResource Tags { get; }
    public NotionResource Notion { get; }
    public MetadataFieldsResource MetadataFields { get; }
    public SpeakersResource Speakers { get; }
    public SpeakerInvitesResource SpeakerInvites { get; }
    public VoicesResource Voices { get; }
    public SearchResource Search { get; }
    public SupportResource Support { get; }
    public MeResource Me { get; }
    public ConnectResource Connect { get; }
    public BillingResource Billing { get; }
    public LanguagesResource Languages { get; }
    public RtmpResource Rtmp { get; }
    public EventsResource Events { get; }
    public MetaResource Meta { get; }

    public void Dispose() => _t.Dispose();

    public ValueTask DisposeAsync()
    {
        _t.Dispose();
        return default;
    }
}
