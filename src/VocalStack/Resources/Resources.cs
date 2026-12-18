using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using VocalStack.Models;

namespace VocalStack;

public abstract class ResourceGroup
{
    private protected readonly Transport T;

    private protected ResourceGroup(Transport t) => T = t;

    private protected static string Seg(string value) => Transport.Seg(value);
}

public sealed class CorrectionsResource : ResourceGroup
{
    internal CorrectionsResource(Transport t) : base(t) { }

    public Task<Correction> RevertAsync(string correctionId, CancellationToken cancellationToken = default) =>
        T.SendAsync<Correction>(Request.Post($"/v1/corrections/{Seg(correctionId)}/revert"), cancellationToken);
}

public sealed class ShareLinksResource : ResourceGroup
{
    internal ShareLinksResource(Transport t) : base(t) { }

    public Task<SharedTranscript> OpenAsync(string code, CancellationToken cancellationToken = default) =>
        T.SendAsync<SharedTranscript>(Request.Get($"/v1/shares/{Seg(code)}") with { Anonymous = true }, cancellationToken);

    public Task<ShareLink> UpdateAsync(string id, UpdateShareLink update, CancellationToken cancellationToken = default) =>
        T.SendAsync<ShareLink>(Request.Patch($"/v1/share-links/{Seg(id)}", update), cancellationToken);

    public Task<ShareLink> RevokeAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<ShareLink>(Request.Delete($"/v1/share-links/{Seg(id)}"), cancellationToken);
}

public sealed class SupportResource : ResourceGroup
{
    internal SupportResource(Transport t) : base(t) { }

    public Task<SupportTicket> CreateTicketAsync(CreateSupportTicket ticket, CancellationToken cancellationToken = default) =>
        T.SendAsync<SupportTicket>(Request.Post("/v1/support/tickets", ticket), cancellationToken);

    public Task<SupportTicket> CreateTicketAsync(string message, CancellationToken cancellationToken = default) =>
        CreateTicketAsync(new CreateSupportTicket { Message = message }, cancellationToken);

    public async Task<IReadOnlyList<SupportTicket>> ListTicketsAsync(CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<SupportTicket>(c => Request.Get("/v1/support/tickets", Query.Of().Add("cursor", c)), "tickets", cancellationToken).ConfigureAwait(false);

    public Task<SupportThread> GetTicketAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<SupportThread>(Request.Get($"/v1/support/tickets/{Seg(id)}"), cancellationToken);

    public Task<SupportMessage> ReplyTicketAsync(string id, string message, CancellationToken cancellationToken = default) =>
        T.SendAsync<SupportMessage>(Request.Post($"/v1/support/tickets/{Seg(id)}/messages", new ReplySupportTicket { Message = message }), cancellationToken);

    public Task<SupportTicket> CloseTicketAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<SupportTicket>(Request.Post($"/v1/support/tickets/{Seg(id)}/close"), cancellationToken);
}

public sealed class TagsResource : ResourceGroup
{
    internal TagsResource(Transport t) : base(t) { }

    public async Task<IReadOnlyList<Tag>> ListAsync(CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<Tag>(c => Request.Get("/v1/tags", Query.Of().Add("cursor", c)), "tags", cancellationToken).ConfigureAwait(false);

    public Task<Tag> CreateAsync(CreateTag tag, CancellationToken cancellationToken = default) =>
        T.SendAsync<Tag>(Request.Post("/v1/tags", tag), cancellationToken);

    public Task<Tag> CreateAsync(string name, string? color = null, CancellationToken cancellationToken = default) =>
        CreateAsync(new CreateTag { Name = name, Color = color }, cancellationToken);

    public Task<Tag> UpdateAsync(string id, UpdateTag update, CancellationToken cancellationToken = default) =>
        T.SendAsync<Tag>(Request.Patch($"/v1/tags/{Seg(id)}", update), cancellationToken);

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Delete($"/v1/tags/{Seg(id)}"), cancellationToken);

    public Task<Tag> TagTranscriptionsAsync(string id, IEnumerable<string>? add = null, IEnumerable<string>? remove = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Tag>(Request.Post($"/v1/tags/{Seg(id)}/transcriptions", new TagTranscriptions { Add = add?.ToList() ?? [], Remove = remove?.ToList() ?? [] }), cancellationToken);
}

public sealed class NotionResource : ResourceGroup
{
    internal NotionResource(Transport t) : base(t) { }

    public Task<NotionStatus> StatusAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<NotionStatus>(Request.Get("/v1/notion"), cancellationToken);

    public async Task<IReadOnlyList<NotionDestination>> DestinationsAsync(string? q = null, CancellationToken cancellationToken = default) =>
        (await T.SendAsync<NotionDestinationList>(Request.Get("/v1/notion/destinations", Query.Of().Add("q", q)), cancellationToken).ConfigureAwait(false)).Destinations;

    public Task<NotionSend> SendAsync(string transcriptionId, NotionTarget target, NotionSendOptions? options = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<NotionSend>(Request.Post($"/v1/transcriptions/{Seg(transcriptionId)}/notion", new NotionSendRequest { Target = target, Options = options }), cancellationToken);

    public Task<NotionSendStatus> SendStatusAsync(string transcriptionId, CancellationToken cancellationToken = default) =>
        T.SendAsync<NotionSendStatus>(Request.Get($"/v1/transcriptions/{Seg(transcriptionId)}/notion"), cancellationToken);
}

public sealed class MetadataFieldsResource : ResourceGroup
{
    private static readonly string[] Resettable = ["capture", "description", "icon"];

    internal MetadataFieldsResource(Transport t) : base(t) { }

    public async Task<IReadOnlyList<MetadataField>> ListAsync(CancellationToken cancellationToken = default) =>
        (await T.SendAsync<MetadataFieldList>(Request.Get("/v1/metadata-fields"), cancellationToken).ConfigureAwait(false)).Fields;

    public Task<MetadataField> CreateAsync(CreateMetadataField field, CancellationToken cancellationToken = default) =>
        T.SendAsync<MetadataField>(Request.Post("/v1/metadata-fields", field), cancellationToken);

    public Task<MetadataField> UpdateAsync(string id, UpdateMetadataField update, IEnumerable<string>? reset = null, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToNode(update, VocalStackJson.Options) as JsonObject ?? new JsonObject();
        foreach (var k in reset ?? [])
        {
            if (!Resettable.Contains(k)) throw new ArgumentException($"only {string.Join(", ", Resettable)} can be reset", nameof(reset));
            body[k] = null;
        }
        return T.SendAsync<MetadataField>(Request.Patch($"/v1/metadata-fields/{Seg(id)}", body), cancellationToken);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Delete($"/v1/metadata-fields/{Seg(id)}"), cancellationToken);

    public async Task<IReadOnlyList<MetadataValue>> ValuesAsync(string id, string? q = null, int? limit = null, CancellationToken cancellationToken = default) =>
        (await T.SendAsync<MetadataValueList>(Request.Get($"/v1/metadata-fields/{Seg(id)}/values", Query.Of().Add("q", q).Add("limit", limit)), cancellationToken).ConfigureAwait(false)).Values;

    public async Task<IReadOnlyList<MetadataIcon>> IconsAsync(CancellationToken cancellationToken = default) =>
        (await T.SendAsync<MetadataIconList>(Request.Get("/v1/metadata-icons"), cancellationToken).ConfigureAwait(false)).Icons;

    public async Task<IReadOnlyList<MetadataFieldTypeInfo>> TypesAsync(CancellationToken cancellationToken = default) =>
        (await T.SendAsync<MetadataFieldTypeList>(Request.Get("/v1/metadata-field-types"), cancellationToken).ConfigureAwait(false)).Types;
}

public sealed record UploadProgress(long Sent, long Total);

public sealed class UploadsResource : ResourceGroup
{
    internal UploadsResource(Transport t) : base(t) { }

    public Task<FileUpload> CreateAsync(string name, long bytes, string? mime = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<FileUpload>(Request.Post("/v1/uploads", new CreateFileUpload { Name = name, Bytes = bytes, Mime = mime }), cancellationToken);

    public Task<FileUpload> CompleteAsync(string id, IEnumerable<FileUploadedPart> parts, CancellationToken cancellationToken = default) =>
        T.SendAsync<FileUpload>(Request.Post($"/v1/uploads/{Seg(id)}/complete", new CompleteFileUpload { Parts = [.. parts] }), cancellationToken);

    public async Task<FileUpload> SendAsync(FileInput file, string? mime = null, int concurrency = 4, IProgress<UploadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var whole = file.Path is not null ? file : FileInput.FromBytes(await file.ReadAllAsync(cancellationToken).ConfigureAwait(false), file.Name, file.ContentType);
        var size = whole.Length ?? 0;
        var up = await CreateAsync(file.Name, size, mime ?? file.ContentType, cancellationToken).ConfigureAwait(false);
        var etags = new SortedDictionary<long, string>();
        long sent = 0;
        using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        async Task One(FileUploadPart part)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var body = await whole.ReadRangeAsync((part.Number - 1) * up.PartBytes, (int)part.Bytes, cancellationToken).ConfigureAwait(false);
                for (var attempt = 0; ; attempt++)
                {
                    HttpResponseMessage resp;
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Put, part.Url) { Content = new ByteArrayContent(body) };
                        resp = await T.Http.SendAsync(req, cancellationToken).ConfigureAwait(false);
                    }
                    catch (HttpRequestException e)
                    {
                        if (attempt == 2) throw new VocalStackException("unavailable", $"part {part.Number} could not reach storage", retryable: true, innerException: e);
                        continue;
                    }
                    using (resp)
                    {
                        var status = (int)resp.StatusCode;
                        if (status < 300)
                        {
                            var etag = resp.Headers.ETag?.ToString() ?? (resp.Headers.TryGetValues("ETag", out var v) ? v.FirstOrDefault() : null);
                            if (string.IsNullOrEmpty(etag)) throw new VocalStackException("unavailable", $"part {part.Number} was sent but storage gave no ETag");
                            long total;
                            lock (etags)
                            {
                                etags[part.Number] = etag;
                                sent += part.Bytes;
                                total = sent;
                            }
                            progress?.Report(new UploadProgress(total, size));
                            return;
                        }
                        if (status < 500 || attempt == 2) throw new VocalStackException("invalid_state", $"storage refused part {part.Number} ({status})");
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        }
        await Task.WhenAll((up.Parts ?? []).Select(One)).ConfigureAwait(false);
        return await CompleteAsync(up.Id, etags.Select(e => new FileUploadedPart { Number = e.Key, Etag = e.Value }), cancellationToken).ConfigureAwait(false);
    }
}

public sealed class VoicesResource : ResourceGroup
{
    internal VoicesResource(Transport t) : base(t) { }

    public Task<VoiceCatalogue> AvailableAsync(string lang, string? transcription = null, string? listenerToken = null, string? shareCode = null, bool asOwner = true, CancellationToken cancellationToken = default) =>
        T.SendAsync<VoiceCatalogue>(
            Request.Get("/v1/voices/available", Query.Of().Listener(listenerToken, shareCode).Add("lang", lang).Add("transcription", transcription)) with { Anonymous = !asOwner },
            cancellationToken);

    public Task<byte[]> PreviewAsync(string voice, string lang, string? format = null, CancellationToken cancellationToken = default) =>
        T.BytesAsync(Request.Get("/v1/voices/preview", Query.Of().Add("voice", voice).Add("lang", lang).Add("format", format)), cancellationToken);
}

public sealed class SpeakersResource : ResourceGroup
{
    internal SpeakersResource(Transport t) : base(t) { }

    public async Task<IReadOnlyList<Speaker>> ListAsync(string? lifecycle = null, CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<Speaker>(c => Request.Get("/v1/speakers", Query.Of().Add("lifecycle", lifecycle).Add("cursor", c)), "speakers", cancellationToken).ConfigureAwait(false);

    public Task<Speaker> GetAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<Speaker>(Request.Get($"/v1/speakers/{Seg(id)}"), cancellationToken);

    public Task<Speaker> ArchiveAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<Speaker>(Request.Post($"/v1/speakers/{Seg(id)}/archive"), cancellationToken);

    public Task<Speaker> RestoreAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<Speaker>(Request.Post($"/v1/speakers/{Seg(id)}/restore"), cancellationToken);

    public Task<ManyResult> ArchiveManyAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) =>
        T.SendAsync<ManyResult>(Request.Post("/v1/speakers/archive", new ManyIds { Ids = [.. ids] }), cancellationToken);

    public Task<ManyResult> RestoreManyAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) =>
        T.SendAsync<ManyResult>(Request.Post("/v1/speakers/restore", new ManyIds { Ids = [.. ids] }), cancellationToken);

    public Task<ManyResult> DeleteManyAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) =>
        T.SendAsync<ManyResult>(Request.Post("/v1/speakers/delete", new ManyIds { Ids = [.. ids] }), cancellationToken);

    public async Task<Speaker> CreateAsync(CreateSpeaker speaker, FileInput? sample = null, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(speaker);
        var meta = JsonSerializer.Serialize(speaker, VocalStackJson.Options);
        var data = sample is null ? null : await sample.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var request = new Request(HttpMethod.Post, "/v1/speakers")
        {
            IdempotencyKey = idempotencyKey,
            Content = () => Multipart(meta, sample, data, "sample.webm"),
        };
        return await T.SendAsync<Speaker>(request, cancellationToken).ConfigureAwait(false);
    }

    internal static MultipartFormDataContent Multipart(string meta, FileInput? sample, byte[]? data, string defaultName)
    {
        var form = new MultipartFormDataContent();
        var m = new StringContent(meta, Encoding.UTF8);
        m.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        form.Add(m, "meta");
        if (sample is not null && data is not null) form.Add(FileInput.Part(data, sample.ContentType), "sample", string.IsNullOrEmpty(sample.Name) ? defaultName : sample.Name);
        return form;
    }

    public Task<Speaker> CreateFromAppearanceAsync(CreateSpeakerFromAppearance speaker, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Speaker>(Request.Post("/v1/speakers/from-appearance", speaker) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public Task<AppearanceSamples> AppearanceSamplesAsync(string transcriptionId, int appearance, IEnumerable<SampleSpan>? spans = null, CancellationToken cancellationToken = default)
    {
        var picked = spans?.ToList();
        var q = Query.Of()
            .Add("transcription", transcriptionId)
            .Add("appearance", appearance)
            .Add("spans", picked is { Count: > 0 } ? string.Join(",", picked.Select(s => $"{Query.Num(s.Start)}-{Query.Num(s.End)}")) : null);
        return T.SendAsync<AppearanceSamples>(Request.Get("/v1/speakers/from-appearance/samples", q), cancellationToken);
    }

    public Task<Speaker> SetConsentAsync(string id, string consent, string? name = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Speaker>(Request.Post($"/v1/speakers/{Seg(id)}/consent", new SetConsent { Consent = consent, Name = name }), cancellationToken);

    public Task<Speaker> UpdateAsync(string id, PatchSpeaker update, CancellationToken cancellationToken = default) =>
        T.SendAsync<Speaker>(Request.Patch($"/v1/speakers/{Seg(id)}", update), cancellationToken);

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Delete($"/v1/speakers/{Seg(id)}"), cancellationToken);

    public Task<byte[]> VoicePreviewAsync(string id, string? lang = null, string? format = null, string? transcription = null, string? listenerToken = null, string? shareCode = null, bool asOwner = true, CancellationToken cancellationToken = default) =>
        T.BytesAsync(
            Request.Get($"/v1/speakers/{Seg(id)}/preview", Query.Of().Listener(listenerToken, shareCode).Add("lang", lang).Add("format", format).Add("transcription", transcription)) with { Anonymous = !asOwner },
            cancellationToken);

    public Task<byte[]> SampleAsync(string id, CancellationToken cancellationToken = default) =>
        T.BytesAsync(Request.Get($"/v1/speakers/{Seg(id)}/sample"), cancellationToken);

    public async Task<IReadOnlyList<SpeakerInvite>> ListInvitesAsync(CancellationToken cancellationToken = default) =>
        (await T.SendAsync<SpeakerInviteList>(Request.Get("/v1/speakers/invites"), cancellationToken).ConfigureAwait(false)).Invites;

    public Task<SpeakerInvite> InviteAsync(CreateSpeakerInvite invite, CancellationToken cancellationToken = default) =>
        T.SendAsync<SpeakerInvite>(Request.Post("/v1/speakers/invites", invite), cancellationToken);

    public Task CancelInviteAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Delete($"/v1/speakers/invites/{Seg(id)}"), cancellationToken);

    public Task<SpeakerInvite> RenewInviteAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<SpeakerInvite>(Request.Post($"/v1/speakers/invites/{Seg(id)}/renew"), cancellationToken);
}

public sealed class SpeakerInvitesResource : ResourceGroup
{
    internal SpeakerInvitesResource(Transport t) : base(t) { }

    public Task<OpenSpeakerInvite> GetAsync(string token, CancellationToken cancellationToken = default) =>
        T.SendAsync<OpenSpeakerInvite>(Request.Get($"/v1/speaker-invites/{Seg(token)}") with { Anonymous = true }, cancellationToken);

    public async Task<JsonElement> SubmitAsync(string token, FileInput sample, bool consent, string? email = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var meta = JsonSerializer.Serialize(new SubmitSpeakerInvite { Consent = consent, Email = email }, VocalStackJson.Options);
        var data = await sample.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var request = new Request(HttpMethod.Post, $"/v1/speaker-invites/{Seg(token)}")
        {
            Anonymous = true,
            Content = () => SpeakersResource.Multipart(meta, sample, data, "sample.webm"),
        };
        return await T.SendAsync<JsonElement>(request, cancellationToken).ConfigureAwait(false);
    }

    public Task<SpeakerConsentWithdrawal> WithdrawalAsync(string token, CancellationToken cancellationToken = default) =>
        T.SendAsync<SpeakerConsentWithdrawal>(Request.Get($"/v1/speaker-invites/withdraw/{Seg(token)}") with { Anonymous = true }, cancellationToken);

    public Task<SpeakerConsentWithdrawal> WithdrawAsync(string token, CancellationToken cancellationToken = default) =>
        T.SendAsync<SpeakerConsentWithdrawal>(Request.Post($"/v1/speaker-invites/withdraw/{Seg(token)}") with { Anonymous = true }, cancellationToken);
}

public sealed record SearchOptions
{
    public IReadOnlyList<string>? Broadcasts { get; init; }
    public IReadOnlyList<string>? ListenerTokens { get; init; }
    public string? Transcription { get; init; }
    public string? Lang { get; init; }
    public int? Limit { get; init; }
    public TranscriptionFilter? Filter { get; init; }
}

public sealed class SearchResource : ResourceGroup
{
    internal SearchResource(Transport t) : base(t) { }

    public Task<SearchResults> QueryAsync(string q, SearchOptions? options = null, CancellationToken cancellationToken = default)
    {
        var o = options ?? new SearchOptions();
        var query = Query.Of()
            .Add("q", q)
            .Add("broadcasts", o.Broadcasts is { Count: > 0 } b ? string.Join(",", b) : null)
            .Add("listenerTokens", o.ListenerTokens is { Count: > 0 } l ? string.Join(",", l) : null)
            .Add("transcription", o.Transcription)
            .Add("lang", o.Lang)
            .Add("limit", o.Limit);
        o.Filter?.AddTo(query, withQ: false, withBroadcast: false);
        return T.SendAsync<SearchResults>(Request.Get("/v1/search", query), cancellationToken);
    }

    public Task<VectorResults> VectorAsync(string q, string? transcription = null, TranscriptionFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var query = Query.Of().Add("q", q).Add("transcription", transcription);
        filter?.AddTo(query, withQ: false, withBroadcast: false);
        return T.SendAsync<VectorResults>(Request.Get("/v1/search/vector", query), cancellationToken);
    }
}

public sealed class MeResource : ResourceGroup
{
    internal MeResource(Transport t) : base(t) { }

    public Task<JsonElement> GetAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<JsonElement>(Request.Get("/v1/me"), cancellationToken);
}

public sealed class ConnectResource : ResourceGroup
{
    internal ConnectResource(Transport t) : base(t) { }

    public Task<ConnectToken> TokenAsync(string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken = default)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("code_verifier", codeVerifier),
            new("redirect_uri", redirectUri),
        };
        var request = new Request(HttpMethod.Post, "/v1/connect/token")
        {
            Anonymous = true,
            NoRetry = true,
            OAuthErrors = true,
            Content = () => new FormUrlEncodedContent(form),
        };
        return T.SendAsync<ConnectToken>(request, cancellationToken);
    }

    public Task RevokeAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Post("/v1/connect/revoke") with { NoRetry = true }, cancellationToken);
}

public sealed class BillingResource : ResourceGroup
{
    internal BillingResource(Transport t) : base(t) { }

    public Task<BillingView> GetAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<BillingView>(Request.Get("/v1/billing"), cancellationToken);

    public Task<PlanList> PlansAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<PlanList>(Request.Get("/v1/billing/plans"), cancellationToken);

    public Task<LedgerPage> LedgerAsync(string? cursor = null, int? limit = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<LedgerPage>(Request.Get("/v1/billing/ledger", Query.Of().Add("cursor", cursor).Add("limit", limit)), cancellationToken);

    public Task<ChargePage> ChargesAsync(string? cursor = null, int? limit = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<ChargePage>(Request.Get("/v1/billing/charges", Query.Of().Add("cursor", cursor).Add("limit", limit)), cancellationToken);

    public Task<CheckoutView> CreateCheckoutAsync(CreateCheckout checkout, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<CheckoutView>(Request.Post("/v1/billing/checkouts", checkout) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public Task<CheckoutView> GetCheckoutAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<CheckoutView>(Request.Get($"/v1/billing/checkouts/{Seg(id)}"), cancellationToken);

    public Task<SubscriptionView> CancelSubscriptionAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<SubscriptionView>(Request.Post("/v1/billing/subscription/cancel"), cancellationToken);

    public Task<SubscriptionView> UncancelSubscriptionAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<SubscriptionView>(Request.Post("/v1/billing/subscription/uncancel"), cancellationToken);

    public Task<AutoTopUpView> SetAutoTopUpAsync(AutoTopUpSettings settings, CancellationToken cancellationToken = default) =>
        T.SendAsync<AutoTopUpView>(Request.Put("/v1/billing/auto-top-up", settings), cancellationToken);

    public Task<PortalLink> PortalAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<PortalLink>(Request.Get("/v1/billing/portal"), cancellationToken);

    public Task<AutoTopUpView> RetryAutoTopUpAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<AutoTopUpView>(Request.Post("/v1/billing/auto-top-up/retry"), cancellationToken);

    public Task<LowBalanceAlertView> SetLowBalanceAlertAsync(LowBalanceAlertSettings settings, CancellationToken cancellationToken = default) =>
        T.SendAsync<LowBalanceAlertView>(Request.Put("/v1/billing/low-balance-alert", settings), cancellationToken);

    public Task<SubscriptionView> SetIntervalAsync(SetInterval interval, CancellationToken cancellationToken = default) =>
        T.SendAsync<SubscriptionView>(Request.Post("/v1/billing/subscription/interval", interval), cancellationToken);

    public Task<SubscriptionView> OptInYearlyAsync(YearlyOptIn optIn, CancellationToken cancellationToken = default) =>
        T.SendAsync<SubscriptionView>(Request.Post("/v1/billing/subscription/yearly-opt-in", optIn), cancellationToken);

    public Task<SubscriptionView> UnsetIntervalAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<SubscriptionView>(Request.Delete("/v1/billing/subscription/interval"), cancellationToken);

    public Task<UsageReport> UsageAsync(string? startDate = null, string? endDate = null, string? tz = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<UsageReport>(Request.Get("/v1/billing/usage", Query.Of().Add("startDate", startDate).Add("endDate", endDate).Add("tz", tz)), cancellationToken);

    public Task<UsageChargePage> UsageChargesAsync(string? startDate = null, string? endDate = null, string? tz = null, string? kind = null, string? source = null, string? cursor = null, int? limit = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<UsageChargePage>(
            Request.Get("/v1/billing/usage/charges", Query.Of().Add("startDate", startDate).Add("endDate", endDate).Add("tz", tz).Add("kind", kind).Add("source", source).Add("cursor", cursor).Add("limit", limit)),
            cancellationToken);

    public Task<PaymentPage> PaymentsAsync(string? cursor = null, int? limit = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<PaymentPage>(Request.Get("/v1/billing/payments", Query.Of().Add("cursor", cursor).Add("limit", limit)), cancellationToken);

    public Task<PaymentDocument> PaymentDocumentAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<PaymentDocument>(Request.Get($"/v1/billing/payments/{Seg(id)}/document"), cancellationToken);

    public Task<PaymentMethodList> PaymentMethodsAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<PaymentMethodList>(Request.Get("/v1/billing/payment-methods"), cancellationToken);

    public Task DeletePaymentMethodAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Delete($"/v1/billing/payment-methods/{Seg(id)}"), cancellationToken);

    public Task<PortalLink> ManagePaymentMethodsAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<PortalLink>(Request.Post("/v1/billing/payment-methods/manage"), cancellationToken);

    public Task<BillingDetails> DetailsAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<BillingDetails>(Request.Get("/v1/billing/details"), cancellationToken);

    public Task<BillingDetails> SetDetailsAsync(BillingDetails details, CancellationToken cancellationToken = default) =>
        T.SendAsync<BillingDetails>(Request.Put("/v1/billing/details", details), cancellationToken);

    public Task<PromoCodeView> CheckPromoCodeAsync(CheckPromoCode check, CancellationToken cancellationToken = default) =>
        T.SendAsync<PromoCodeView>(Request.Post("/v1/billing/promo-codes/check", check), cancellationToken);
}

public sealed class LanguagesResource : ResourceGroup
{
    internal LanguagesResource(Transport t) : base(t) { }

    public Task<LanguageLists> ListAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<LanguageLists>(Request.Get("/v1/languages"), cancellationToken);
}

public sealed class RtmpResource : ResourceGroup
{
    internal RtmpResource(Transport t) : base(t) { }

    public Task<RtmpStatus> StatusAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<RtmpStatus>(Request.Get("/v1/rtmp"), cancellationToken);

    public Task<CreatedAppStreamKey> CreateKeyAsync(CreateAppStreamKey key, CancellationToken cancellationToken = default) =>
        T.SendAsync<CreatedAppStreamKey>(Request.Post("/v1/rtmp/keys", key), cancellationToken);

    public async Task<IReadOnlyList<AppStreamKey>> ListKeysAsync(CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<AppStreamKey>(c => Request.Get("/v1/rtmp/keys", Query.Of().Add("cursor", c)), "keys", cancellationToken).ConfigureAwait(false);

    public Task DeleteKeyAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Delete($"/v1/rtmp/keys/{Seg(id)}"), cancellationToken);
}

public sealed class EventsResource : ResourceGroup
{
    internal EventsResource(Transport t) : base(t) { }

    public async Task<EventSocket> AccountAsync(CancellationToken cancellationToken = default)
    {
        var headers = await T.AuthHeadersAsync(cancellationToken).ConfigureAwait(false);
        return await EventSocket.OpenAsync(T.Http, T.WsUrl("/v1/events"), headers, T.ReadyDeadline, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class MetaResource : ResourceGroup
{
    internal MetaResource(Transport t) : base(t) { }

    public Task<Health> HealthAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<Health>(Request.Get("/v1/health"), cancellationToken);

    public Task<ServiceStatus> StatusAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<ServiceStatus>(Request.Get("/v1/status"), cancellationToken);

    public Task<JsonElement> OpenApiAsync(CancellationToken cancellationToken = default) =>
        T.SendAsync<JsonElement>(Request.Get("/v1/openapi.json"), cancellationToken);

    public Task<ClientPolicy> ClientPolicyAsync(string client, CancellationToken cancellationToken = default) =>
        T.SendAsync<ClientPolicy>(Request.Get($"/v1/clients/{Seg(client)}"), cancellationToken);
}
