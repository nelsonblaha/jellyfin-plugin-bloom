using System;
using System.Buffers.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Bloom.Api;

/// <summary>
/// Server-to-server API. Not authenticated with Jellyfin accounts: every call is signed with the
/// calling server's key (or carries a stream token), and checked against the friend list.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("Bloom/Peer")]
public class PeerController : ControllerBase
{
    private const int MaxBodyBytes = 256 * 1024;

    private readonly FederationStore _store;
    private readonly ServerIdentity _identity;
    private readonly NonceCache _nonces;
    private readonly PairingService _pairing;
    private readonly CatalogService _catalog;
    private readonly SyncService _sync;
    private readonly PeerClient _client;
    private readonly FederationPaths _paths;
    private readonly ILibraryManager _libraryManager;
    private readonly ITrickplayManager _trickplay;
    private readonly StreamActivity _activity;
    private readonly ILogger<PeerController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeerController"/> class.
    /// </summary>
    /// <param name="store">Store.</param>
    /// <param name="identity">Identity.</param>
    /// <param name="nonces">Nonce cache.</param>
    /// <param name="pairing">Pairing.</param>
    /// <param name="catalog">Catalog.</param>
    /// <param name="sync">Sync.</param>
    /// <param name="client">Peer client.</param>
    /// <param name="paths">Paths.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="trickplay">Jellyfin's trickplay files.</param>
    /// <param name="activity">What is streamed between this server and its friends.</param>
    /// <param name="logger">Logger.</param>
    public PeerController(
        FederationStore store,
        ServerIdentity identity,
        NonceCache nonces,
        PairingService pairing,
        CatalogService catalog,
        SyncService sync,
        PeerClient client,
        FederationPaths paths,
        ILibraryManager libraryManager,
        ITrickplayManager trickplay,
        StreamActivity activity,
        ILogger<PeerController> logger)
    {
        _store = store;
        _identity = identity;
        _nonces = nonces;
        _pairing = pairing;
        _catalog = catalog;
        _sync = sync;
        _client = client;
        _paths = paths;
        _libraryManager = libraryManager;
        _trickplay = trickplay;
        _activity = activity;
        _logger = logger;
    }

    /// <summary>
    /// Public information about this server (used to check that an URL is reachable).
    /// </summary>
    /// <returns>Info.</returns>
    [HttpGet("Info")]
    public ActionResult<ServerInfoResponse> Info() => new ServerInfoResponse
    {
        Id = _identity.ServerId,
        Name = _store.GetDisplayName(),
        Fingerprint = _identity.Fingerprint,
        Version = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0",
        Protocol = FedProtocol.Version,
        InviteLinks = true
    };

    /// <summary>
    /// What an invite link leads to: who invites, with which key, and what they share. The friend's server reads it
    /// before pairing and checks the key against the server id in the link; the token in the link is the secret.
    /// </summary>
    /// <param name="code">Code, from the link.</param>
    /// <returns>The invite, or 404 if it is unknown, used or expired.</returns>
    [HttpGet("Invite/{code}")]
    public ActionResult Invite([FromRoute] string code)
    {
        if (_pairing.FindInvite(code) is not { } found)
        {
            return Unsigned(StatusCodes.Status404NotFound, "UnknownInvite");
        }

        Response.Headers.CacheControl = "no-store";
        return JsonContent(StatusCodes.Status200OK, JsonSerializer.Serialize(
            new InviteDetails
            {
                V = FedProtocol.Version,
                Name = _store.GetDisplayName(),
                Key = _identity.PublicKey,
                Exp = new DateTimeOffset(DateTime.SpecifyKind(found.Invite.ExpiresUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                Libraries = _catalog.DescribeLibraries(found.Invite.SharedLibraryIds)
            },
            Models.Json.Options));
    }

    /// <summary>
    /// Completes the key exchange started by an invite.
    /// </summary>
    /// <returns>Signed answer.</returns>
    [HttpPost("Pair")]
    public async Task<ActionResult> Pair()
    {
        PairRequest? pairRequest = null;
        var verified = await VerifyAsync(
            (sender, body) =>
            {
                try
                {
                    pairRequest = JsonSerializer.Deserialize<PairRequest>(body, Models.Json.Options);
                }
                catch (JsonException)
                {
                    return null;
                }

                // The new friend signs with the key it announces, and its id is derived from that key.
                return pairRequest is not null
                    && pairRequest.Id == sender
                    && ServerIdentity.IsValidPublicKey(pairRequest.Key)
                    && ServerIdentity.ComputeServerId(pairRequest.Key) == sender
                    ? pairRequest.Key
                    : null;
            }).ConfigureAwait(false);

        if (verified.Error is not null)
        {
            return verified.Error;
        }

        try
        {
            return Signed(_pairing.HandlePairRequest(pairRequest!), verified.Nonce!);
        }
        catch (FederationException ex)
        {
            _logger.LogWarning("Bloom: pairing refused: {Message}", ex.Message);
            return SignedError(StatusCodes.Status403Forbidden, ex.Key, verified.Nonce!);
        }
    }

    /// <summary>
    /// Lists the libraries shared with the caller (also refreshes its name and URL).
    /// </summary>
    /// <returns>Signed answer.</returns>
    [HttpPost("Libraries")]
    public async Task<ActionResult> Libraries()
    {
        var verified = await VerifyFromPeerAsync().ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        HelloRequest? hello = null;
        try
        {
            hello = JsonSerializer.Deserialize<HelloRequest>(verified.Body!, Models.Json.Options);
        }
        catch (JsonException)
        {
        }

        var url = PairingService.NormalizeUrl(hello?.Url);
        if (url is not null && url != verified.Peer!.Url && !await _client.ServesPeerAsync(url, verified.Peer, HttpContext.RequestAborted).ConfigureAwait(false))
        {
            _logger.LogWarning("Bloom: {Peer} announced a new address {Url} that does not answer as {Peer}, keeping {Old}", verified.Peer.Name, url, verified.Peer.Name, verified.Peer.Url);
            url = null;
        }

        _store.UpdatePeer(verified.Peer!.Id, p =>
        {
            p.LastSeen = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(hello?.Name))
            {
                p.Name = hello.Name.Trim();
            }

            if (url is not null)
            {
                p.Url = url;
            }

            if (hello is not null)
            {
                p.Sleeps = hello.Sleeps;
            }
        });

        return Signed(
            new CatalogLibrariesResponse
            {
                ServerName = _store.GetDisplayName(),
                Libraries = _catalog.GetSharedLibraries(verified.Peer),
                Sleeps = _store.Snapshot().Settings.SleepsWhenIdle,
                IntroTag = OwnIntro() is null ? null : _store.Snapshot().Settings.IntroTag
            },
            verified.Nonce!);
    }

    /// <summary>
    /// Returns a page of a shared library.
    /// </summary>
    /// <param name="library">Library id.</param>
    /// <param name="start">Start index.</param>
    /// <param name="limit">Page size.</param>
    /// <returns>Signed answer.</returns>
    [HttpGet("Catalog")]
    public async Task<ActionResult> Catalog([FromQuery] string library, [FromQuery] int start = 0, [FromQuery] int limit = 500)
    {
        var verified = await VerifyFromPeerAsync().ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        if (!CatalogService.TryParseCatalogId(library, out var libraryId, out var mixedType))
        {
            return SignedError(StatusCodes.Status400BadRequest, "InvalidLibrary", verified.Nonce!);
        }

        var page = await _catalog.GetPageAsync(verified.Peer!, libraryId, mixedType, start, limit, HttpContext.RequestAborted).ConfigureAwait(false);
        return page is null
            ? SignedError(StatusCodes.Status404NotFound, "LibraryNotShared", verified.Nonce!)
            : Signed(page, verified.Nonce!);
    }

    /// <summary>
    /// Returns an image of a shared item.
    /// </summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="imageType">Image type.</param>
    /// <returns>The image.</returns>
    [HttpGet("Image/{itemId}/{imageType}")]
    public async Task<ActionResult> Image([FromRoute] Guid itemId, [FromRoute] ImageType imageType)
    {
        var verified = await VerifyFromPeerAsync().ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null || !_catalog.IsItemShared(verified.Peer!, item))
        {
            return NotFound();
        }

        var image = item.GetImageInfo(imageType, 0);
        if (image is null || !image.IsLocalFile || !System.IO.File.Exists(image.Path))
        {
            return NotFound();
        }

        return PhysicalFile(image.Path, MimeTypes.GetMimeType(image.Path));
    }

    /// <summary>
    /// Returns an external subtitle file of a shared item.
    /// </summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="index">Stream index.</param>
    /// <returns>The subtitle file.</returns>
    [HttpGet("Subtitle/{itemId}/{index}")]
    public async Task<ActionResult> Subtitle([FromRoute] Guid itemId, [FromRoute] int index)
    {
        var verified = await VerifyFromPeerAsync().ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        if (_libraryManager.GetItemById(itemId) is not Video video || !_catalog.IsItemShared(verified.Peer!, video))
        {
            return NotFound();
        }

        var stream = video.GetMediaStreams().FirstOrDefault(s => s.Index == index && s.Type == MediaStreamType.Subtitle && s.IsExternal);
        if (stream is null || string.IsNullOrEmpty(stream.Path) || !System.IO.File.Exists(stream.Path))
        {
            return NotFound();
        }

        return PhysicalFile(stream.Path, MediaTypeNames.Application.Octet);
    }

    /// <summary>Serves a native Jellyfin trickplay sheet for a shared video.</summary>
    /// <param name="itemId">Remote media version's item id.</param>
    /// <param name="width">Thumbnail width.</param>
    /// <param name="index">Sheet index.</param>
    /// <returns>JPEG sheet, if present and shared.</returns>
    [HttpGet("Trickplay/{itemId}/{width}/{index}.jpg")]
    public async Task<ActionResult> Trickplay([FromRoute] Guid itemId, [FromRoute] int width, [FromRoute] int index)
    {
        var verified = await VerifyFromPeerAsync().ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        if (itemId == Guid.Empty || width <= 0 || index < 0 || _libraryManager.GetItemById(itemId) is not Video video
            || video is not (Movie or Episode) || !_catalog.IsItemShared(verified.Peer!, video))
        {
            return NotFound();
        }

        var options = _libraryManager.GetLibraryOptions(video);
        var path = await _trickplay.GetTrickplayTilePathAsync(video, width, index, options.SaveTrickplayWithMedia).ConfigureAwait(false);
        return System.IO.File.Exists(path) ? PhysicalFile(path, MediaTypeNames.Image.Jpeg) : NotFound();
    }

    /// <summary>
    /// Streams the original file of a shared item. Authenticated by a per-friend token because
    /// it is fetched by media players and ffmpeg, which cannot sign requests. Supports HTTP ranges (seeking).
    /// </summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="p">Friend's server id.</param>
    /// <param name="t">Token.</param>
    /// <returns>The file.</returns>
    [HttpGet("Stream/{itemId}")]
    [HttpHead("Stream/{itemId}")]
    public ActionResult Stream([FromRoute] Guid itemId, [FromQuery] string? p, [FromQuery] string? t)
    {
        var (error, peer, video) = ResolveStream(itemId, p, t);
        if (error is not null)
        {
            return error;
        }

        var path = video!.Path;
        if (HttpMethods.IsHead(Request.Method))
        {
            // A probe (is it there, how long is it): nothing is read, nothing to show.
            return PhysicalFile(path, MimeTypes.GetMimeType(path), enableRangeProcessing: true);
        }

        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return TrackedFile(peer!, video, file, MimeTypes.GetMimeType(path));
    }

    /// <summary>Lists only segments of this friend's authorized rendition.</summary>
    [HttpGet("Stream/{itemId}/index.m3u8")]
    [HttpHead("Stream/{itemId}/index.m3u8")]
    public ActionResult Playlist([FromRoute] Guid itemId, [FromQuery] string? p, [FromQuery] string? t)
    {
        var (error, stream, _, _) = ResolveVariant(itemId, p, t);
        if (error is not null)
        {
            return error;
        }

        Response.Headers.CacheControl = "private, no-store";
        return Content(stream!.Playlist(p!, t!), "application/vnd.apple.mpegurl");
    }

    /// <summary>Encodes one independently seekable segment on the server that owns the file.</summary>
    [HttpGet("Stream/{itemId}/{segment:int}.ts")]
    public async Task<ActionResult> Segment(
        [FromRoute] Guid itemId, [FromRoute] int segment, [FromQuery] string? p, [FromQuery] string? t, [FromServices] IMediaEncoder encoder)
    {
        var (error, stream, peer, video) = ResolveVariant(itemId, p, t);
        if (error is not null || segment < 0 || segment >= stream!.Count)
        {
            return error ?? NotFound();
        }

        Response.Headers.CacheControl = "private, no-store";
        try
        {
            var bytes = await stream.EncodeAsync(encoder.EncoderPath, video!.Path, segment, HttpContext.RequestAborted).ConfigureAwait(false);
            if (bytes is null)
            {
                Response.Headers.RetryAfter = "2";
                return StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            return TrackedFile(peer!, video, new MemoryStream(bytes, writable: false), "video/mp2t");
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning("Bloom: source encoding failed for item {Id}, segment {Segment}", itemId, segment);
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    private (ActionResult? Error, SourceStream? Stream, PeerRecord? Peer, Video? Video) ResolveVariant(Guid itemId, string? p, string? t)
    {
        var (error, peer, video) = ResolveStream(itemId, p, t);
        if (error is not null || peer?.BandwidthSaver != true || video is not (Movie or Episode)
            || video.VideoType != VideoType.VideoFile || !video.IsFileProtocol || !Path.IsPathFullyQualified(video.Path))
        {
            return (error ?? NotFound(), null, null, null);
        }

        var track = video.GetDefaultVideoStream();
        var stream = SourceStream.Create(track?.Width, track?.Height, track?.VideoRangeType.ToString(),
            video.Container, video.Size is > 0 ? video.Size : new FileInfo(video.Path).Length, video.RunTimeTicks);
        return stream is null ? (NotFound(), null, null, null) : (null, stream, peer, video);
    }

    private (ActionResult? Error, PeerRecord? Peer, Video? Video) ResolveStream(Guid itemId, string? p, string? t)
    {
        var peer = _store.FindPeer(p);
        if (peer is null || !peer.Enabled || peer.RevokedByPeer || !StreamTokens.Verify(peer.StreamSecret, itemId, t))
        {
            return (StatusCode(StatusCodes.Status403Forbidden), null, null);
        }

        if (_libraryManager.GetItemById(itemId) is not Video video || !_catalog.IsItemShared(peer, video))
        {
            return (NotFound(), null, null);
        }

        if (string.IsNullOrEmpty(video.Path) || !System.IO.File.Exists(video.Path))
        {
            return (NotFound(), null, null);
        }

        return (null, peer, video);
    }

    private ActionResult TrackedFile(PeerRecord peer, Video video, Stream content, string mime)
    {
        // What goes out is counted: the activity page shows who reads what, and the log says when it starts and ends.
        // Jellyfin seeks the file to the start of the range asked for and copies what it needs, so counting the reads
        // counts what was sent; the response's Content-Length says what was promised.
        var stream = _activity.InboundStarted(peer, video, Request.Headers.UserAgent.ToString(), HttpContext.Connection.RemoteIpAddress?.ToString());
        var response = Response;
        var file = new StreamActivity.CountingReadStream(
            content,
            _activity,
            stream,
            () => response.ContentLength);
        response.OnCompleted(
            state =>
            {
                var (tracked, counting) = ((StreamActivity.TrackedStream, StreamActivity.CountingReadStream))state;
                _activity.RequestEnded(tracked, counting.ReadBytes, counting.PromisedBytes);
                counting.Dispose();
                return Task.CompletedTask;
            },
            (stream, file));
        return File(file, mime, enableRangeProcessing: true);
    }

    /// <summary>
    /// A friend tells us its catalog changed: sync it soon.
    /// </summary>
    /// <returns>Signed answer.</returns>
    [HttpPost("Notify")]
    public async Task<ActionResult> Notify()
    {
        var verified = await VerifyFromPeerAsync().ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        NotifyRequest? notify = null;
        try
        {
            notify = JsonSerializer.Deserialize<NotifyRequest>(verified.Body!, Models.Json.Options);
        }
        catch (JsonException)
        {
        }

        _store.UpdatePeer(verified.Peer!.Id, p =>
        {
            p.LastSeen = DateTime.UtcNow;
            if (notify is not null)
            {
                p.Sleeps = notify.Sleeps;
            }
        });

        // Also sent by a friend that just started: sync while it is up, even if it sleeps when idle.
        _sync.QueueSync(verified.Peer.Id, TimeSpan.FromSeconds(20));
        return Signed(new { ok = true }, verified.Nonce!);
    }

    /// <summary>
    /// Our intro, which friends play before our movies.
    /// </summary>
    /// <returns>The video.</returns>
    [HttpGet("Intro")]
    public async Task<ActionResult> Intro()
    {
        var verified = await VerifyFromPeerAsync().ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        var path = OwnIntro();
        return path is null ? NotFound() : PhysicalFile(path, FriendIntros.MediaType(path));
    }

    /// <summary>
    /// Does nothing. A friend calls it before playing one of our movies: if this server sleeps when idle, the request
    /// wakes it up (through the proxy that starts it), and the friend waits until it answers.
    /// </summary>
    /// <returns>Nothing.</returns>
    [HttpPost("Wake")]
    public ActionResult Wake() => NoContent();

    /// <summary>
    /// A friend removed us: stop sharing with it and remove its items.
    /// </summary>
    /// <returns>Signed answer.</returns>
    [HttpPost("Unpair")]
    public async Task<ActionResult> Unpair()
    {
        var verified = await VerifyFromPeerAsync(allowInactive: true).ConfigureAwait(false);
        if (verified.Error is not null)
        {
            return verified.Error;
        }

        _logger.LogInformation("Bloom: {Peer} ended the federation", verified.Peer!.Name);
        _store.UpdatePeer(verified.Peer.Id, p => p.RevokedByPeer = true);
        _sync.QueueSync(verified.Peer.Id, TimeSpan.Zero);
        return Signed(new { ok = true }, verified.Nonce!);
    }

    private static ContentResult JsonContent(int status, string json) => new()
    {
        StatusCode = status,
        ContentType = "application/json; charset=utf-8",
        Content = json
    };

    private ContentResult Signed(object payload, string nonce, int status = StatusCodes.Status200OK)
    {
        var json = JsonSerializer.Serialize(payload, payload.GetType(), Models.Json.Options);
        var signature = _identity.Sign(FedProtocol.ResponseSigningInput(_identity.ServerId, nonce, status, Encoding.UTF8.GetBytes(json)));
        Response.Headers[FedProtocol.HeaderSignature] = Base64Url.EncodeToString(signature);
        return JsonContent(status, json);
    }

    // Errors carry their code: the other server shows them in its own language.
    private ContentResult SignedError(int status, string code, string nonce) => Signed(new { error = Text.Get(code), code }, nonce, status);

    private ContentResult Unsigned(int status, string code)
        => JsonContent(status, JsonSerializer.Serialize(new { error = Text.Get(code), code }, Models.Json.Options));

    private async Task<Verified> VerifyFromPeerAsync(bool allowInactive = false)
    {
        PeerRecord? peer = null;
        var result = await VerifyAsync((sender, _) =>
        {
            peer = _store.FindPeer(sender);
            if (peer is null || (!allowInactive && (!peer.Enabled || peer.RevokedByPeer)))
            {
                return null;
            }

            return peer.PublicKey;
        }).ConfigureAwait(false);

        return result with { Peer = peer };
    }

    /// <summary>
    /// Checks the signature headers of the request.
    /// </summary>
    /// <param name="keyResolver">Returns the public key of a sender (given its id and the body), or null if unknown.</param>
    private async Task<Verified> VerifyAsync(Func<string, byte[], string?> keyResolver)
    {
        var headers = Request.Headers;
        string sender = headers[FedProtocol.HeaderSender].ToString();
        string nonce = headers[FedProtocol.HeaderNonce].ToString();
        var signature = FedProtocol.TryDecodeBase64Url(headers[FedProtocol.HeaderSignature].ToString());
        if (!FedProtocol.IsServerId(sender) || string.IsNullOrEmpty(nonce) || nonce.Length > 64 || signature is null
            || !long.TryParse(headers[FedProtocol.HeaderTimestamp].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
        {
            return new Verified(Unsigned(StatusCodes.Status401Unauthorized, "UnsignedRequest"));
        }

        // In seconds, as integers: any timestamp (even absurd) is just "too far off", never an overflow.
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) > (long)FedProtocol.MaxClockSkew.TotalSeconds)
        {
            return new Verified(Unsigned(StatusCodes.Status401Unauthorized, "ClockSkew"));
        }

        byte[] body;
        using (var buffer = new MemoryStream())
        {
            var read = new byte[16 * 1024];
            int n;
            while ((n = await Request.Body.ReadAsync(read).ConfigureAwait(false)) > 0)
            {
                buffer.Write(read, 0, n);
                if (buffer.Length > MaxBodyBytes)
                {
                    return new Verified(Unsigned(StatusCodes.Status413PayloadTooLarge, "RequestTooLarge"));
                }
            }

            body = buffer.ToArray();
        }

        var key = keyResolver(sender, body);
        if (key is null)
        {
            return new Verified(Unsigned(StatusCodes.Status401Unauthorized, "UnknownServer"));
        }

        var input = FedProtocol.RequestSigningInput(
            Request.Method,
            FedProtocol.CanonicalPath(Request.PathBase.Add(Request.Path).Value ?? string.Empty),
            Request.QueryString.Value ?? string.Empty,
            _identity.ServerId,
            sender,
            timestamp,
            nonce,
            body);

        if (!ServerIdentity.Verify(key, input, signature))
        {
            return new Verified(Unsigned(StatusCodes.Status401Unauthorized, "InvalidSignature"));
        }

        if (!_nonces.TryUse(sender, nonce))
        {
            // Full: a flood of requests. 503 makes friends' servers try again a bit later.
            return new Verified(_nonces.IsFull
                ? Unsigned(StatusCodes.Status503ServiceUnavailable, "Busy")
                : Unsigned(StatusCodes.Status401Unauthorized, "ReplayedRequest"));
        }

        return new Verified(null) { Nonce = nonce, Body = body };
    }

    private string? OwnIntro()
    {
        var file = _store.Snapshot().Settings.IntroFile;
        var path = file is null ? null : Path.Combine(_paths.IntroDir, file);
        return path is not null && System.IO.File.Exists(path) ? path : null;
    }

    private sealed record Verified(ActionResult? Error)
    {
        public string? Nonce { get; init; }

        public byte[]? Body { get; init; }

        public PeerRecord? Peer { get; init; }
    }
}
