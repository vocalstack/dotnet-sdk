using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VocalStack.Models;

namespace VocalStack;

public abstract class ParentResource<TModel, TUpdate>
{
    private protected readonly Transport T;
    private protected readonly string Base;
    private protected readonly string Key;

    private protected ParentResource(Transport t, string basePath, string key)
    {
        T = t;
        Base = basePath;
        Key = key;
    }

    private protected string P(string id, string rest = "") => $"{Base}/{Transport.Seg(id)}{rest}";

    public async Task<IReadOnlyList<TModel>> ListAsync(string lifecycle = Lifecycle.Active, CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<TModel>(c => Request.Get(Base, Query.Of().Add("lifecycle", lifecycle).Add("cursor", c)), Key, cancellationToken).ConfigureAwait(false);

    public Task<TModel> GetAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<TModel>(Request.Get(P(id)), cancellationToken);

    public Task<TModel> UpdateAsync(string id, TUpdate update, CancellationToken cancellationToken = default) =>
        T.SendAsync<TModel>(Request.Patch(P(id), update), cancellationToken);

    public Task<TModel> ArchiveAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<TModel>(Request.Post(P(id, "/archive")), cancellationToken);

    public Task<TModel> RestoreAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync<TModel>(Request.Post(P(id, "/restore")), cancellationToken);

    public Task PurgeAsync(string id, CancellationToken cancellationToken = default) =>
        T.SendAsync(Request.Post(P(id, "/purge")), cancellationToken);

    public Task<ManyResult> ArchiveManyAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) =>
        T.SendAsync<ManyResult>(Request.Post($"{Base}/archive", new ManyIds { Ids = [.. ids] }), cancellationToken);

    public Task<ManyResult> RestoreManyAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) =>
        T.SendAsync<ManyResult>(Request.Post($"{Base}/restore", new ManyIds { Ids = [.. ids] }), cancellationToken);

    public Task<ManyResult> PurgeManyAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default) =>
        T.SendAsync<ManyResult>(Request.Post($"{Base}/purge", new ManyIds { Ids = [.. ids] }), cancellationToken);

    public async Task<IReadOnlyList<ShareLink>> ListShareLinksAsync(string id, CancellationToken cancellationToken = default) =>
        await T.AllPagesAsync<ShareLink>(c => Request.Get(P(id, "/share-links"), Query.Of().Add("cursor", c)), "links", cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<Script>> ListScriptsAsync(string id, CancellationToken cancellationToken = default) =>
        Transport.Items<Script>(await T.JsonAsync(Request.Get(P(id, "/scripts")), cancellationToken).ConfigureAwait(false), "scripts");

    public Task<ShareLink> CreateShareLinkAsync(string id, CreateShareLink link, CancellationToken cancellationToken = default) =>
        T.SendAsync<ShareLink>(Request.Post(P(id, "/share-links"), link), cancellationToken);

    public async Task<EventSocket> EventsAsync(string id, string? listenerToken = null, string? shareCode = null, CancellationToken cancellationToken = default)
    {
        var url = T.WsUrl(P(id, "/events"), Query.Of().Listener(listenerToken, shareCode));
        var headers = await T.AuthHeadersAsync(cancellationToken).ConfigureAwait(false);
        return await EventSocket.OpenAsync(T.Http, url, headers, T.ReadyDeadline, cancellationToken).ConfigureAwait(false);
    }
}

public sealed class BroadcastsResource : ParentResource<Broadcast, UpdateBroadcast>
{
    internal BroadcastsResource(Transport t)
        : base(t, "/v1/broadcasts", "broadcasts")
    {
    }

    public Task<Broadcast> CreateAsync(CreateBroadcast broadcast, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<Broadcast>(Request.Post(Base, broadcast) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public Task<PublishGrant> RecordAsync(string id, StartLiveTranscription? start = null, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
        T.SendAsync<PublishGrant>(Request.Post(P(id, "/record"), start ?? new StartLiveTranscription()) with { IdempotencyKey = idempotencyKey }, cancellationToken);

    public Task<Broadcast> AddAudioSourceAsync(string id, CreateAudioSource source, CancellationToken cancellationToken = default) =>
        T.SendAsync<Broadcast>(Request.Post(P(id, "/audio-sources"), source), cancellationToken);

    public Task<Broadcast> RemoveAudioSourceAsync(string id, string sourceId, CancellationToken cancellationToken = default) =>
        T.SendAsync<Broadcast>(Request.Delete(P(id, $"/audio-sources/{Transport.Seg(sourceId)}")), cancellationToken);

    public Task<AudioSourceCheck> CheckAudioSourceAsync(string id, string sourceId, bool fresh = false, CancellationToken cancellationToken = default) =>
        T.SendAsync<AudioSourceCheck>(Request.Get(P(id, $"/audio-sources/{Transport.Seg(sourceId)}/check"), Query.Of().Add("fresh", fresh ? "true" : null)), cancellationToken);
}
