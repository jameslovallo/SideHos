using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SideHos.Core.Favorites;

/// <summary>
/// Resolves a favorite room URL into playable HLS variants. This is a C# port
/// of ShowMo's room resolvers (and SideHos's extension resolvers).
/// </summary>
public sealed class SiteResolver : IDisposable
{
    private const int FetchTimeoutMs = 8000;
    private const int WebSocketTimeoutMs = 12000;

    private static readonly Regex StripchatStateMarker = new(@"__PRELOADED_STATE__\s*=", RegexOptions.Compiled);
    private static readonly Regex BandwidthRegex = new(@"BANDWIDTH=(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ResolutionRegex = new(@"RESOLUTION=(\d+)x(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MetaImageRegex = new(
        @"<meta[^>]+(?:property|name)=[""'](?:og:image|twitter:image)[""'][^>]+content=[""']([^""']+)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MetaImageReverseRegex = new(
        @"<meta[^>]+content=[""']([^""']+)[""'][^>]+(?:property|name)=[""'](?:og:image|twitter:image)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RoomPattern = new(@"^[A-Za-z0-9_.-]{1,64}$", RegexOptions.Compiled);
    private static readonly Regex Fc2RoomPattern = new(@"^[0-9]{1,12}$", RegexOptions.Compiled);

    private static readonly string[] GenericRoomSegments =
    [
        "live", "models", "model", "cam", "cams", "chat", "content",
        "en", "de", "fr", "es", "it", "pt", "ru", "profile",
        "room", "rooms", "video", "videos", "home", "index",
        "girls", "guys", "couples", "trans", "tags", "tag", "search",
        "top", "new", "apps", "community", "support", "blog", "login",
        "register", "signup", "terms", "privacy", "dmca", "faq", "mobile",
        "download", "affiliate", "become-a-model", "streaming", "tokens",
        "stories", "photos", "categories", "category", "live-cams", "members",
        "pricing", "help", "contact", "about",
    ];

    private sealed record SiteDefinition(string Id, string Name, string[] Hosts, Regex? RoomPattern = null);

    private static readonly SiteDefinition[] Sites =
    [
        new("chaturbate", "Chaturbate", ["chaturbate.com", "chaturbate.eu", "chaturbate.global"]),
        new("stripchat", "Stripchat", ["stripchat.com"]),
        new("cam4", "Cam4", ["cam4.com"]),
        new("camsoda", "CamSoda", ["camsoda.com"]),
        new("bongacams", "BongaCams", ["bongacams.com", "bongacams.net"]),
        new("flirt4free", "Flirt4Free", ["flirt4free.com"]),
        new("myfreecams", "MyFreeCams", ["myfreecams.com"]),
        new("streamate", "Streamate", ["streamate.com", "pornhublive.com"]),
        new("xlovecam", "XloveCam", ["xlovecam.com"]),
        new("dreamcam", "Dreamcam", ["dreamcam.com", "dreamcamtrue.com"]),
        new("fc2live", "FC2Live", ["live.fc2.com", "fc2.com"], Fc2RoomPattern),
    ];

    private readonly bool _ownsHttp;

    public SiteResolver(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            var handler = new HttpClientHandler
            {
                CookieContainer = new CookieContainer(),
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = true,
            };
            Http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(FetchTimeoutMs),
            };
            Http.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
            _ownsHttp = true;
        }
        else
        {
            Http = httpClient;
        }
    }

    public HttpClient Http { get; }

    public static RoomInfo? ParseRoomUrl(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var parsed))
        {
            return null;
        }

        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        var site = FindSiteByHost(parsed.Host);
        if (site is null)
        {
            return null;
        }

        var name = ExtractRoomName(parsed, site);
        var pattern = site.RoomPattern ?? RoomPattern;
        if (string.IsNullOrEmpty(name) || !pattern.IsMatch(name))
        {
            return null;
        }

        return new RoomInfo { SiteId = site.Id, SiteName = site.Name, Name = name, Url = parsed.AbsoluteUri };
    }

    public async Task<StreamInfo> ResolveAsync(RoomInfo room, CancellationToken ct = default)
    {
        try
        {
            var resolved = await ResolveCoreAsync(room, ct);
            if (resolved is null)
            {
                return new StreamInfo { Online = false };
            }

            if (resolved.Variants.Count > 0)
            {
                return new StreamInfo { Online = true, Variants = resolved.Variants };
            }

            if (!string.IsNullOrWhiteSpace(resolved.PlaylistUrl))
            {
                return new StreamInfo { Online = true, PlaylistUrl = resolved.PlaylistUrl };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // The resolver treats network and JSON errors as "not online".
        }

        return new StreamInfo { Online = false };
    }

    public async Task<IReadOnlyList<HlsVariant>> GetVariantsAsync(RoomInfo room, CancellationToken ct = default)
    {
        var stream = await ResolveAsync(room, ct);
        if (stream.Variants.Count > 0)
        {
            return stream.Variants;
        }

        if (string.IsNullOrWhiteSpace(stream.PlaylistUrl))
        {
            return [];
        }

        try
        {
            var text = await GetTextAsync(stream.PlaylistUrl, room.Url, null, null, null, ct);
            if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                return [];
            }

            var variants = ParseMasterPlaylist(text, stream.PlaylistUrl);
            if (variants.Count == 0 && text.Contains("#EXTINF", StringComparison.Ordinal))
            {
                variants.Add(new HlsVariant { Url = stream.PlaylistUrl });
            }

            return variants;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    public async Task<RoomCheckResult> CheckRoomAsync(RoomInfo room, uint targetHeight, CancellationToken ct = default)
    {
        var stream = await ResolveAsync(room, ct);
        var variants = stream.Variants;
        if (variants.Count == 0 && !string.IsNullOrWhiteSpace(stream.PlaylistUrl))
        {
            try
            {
                var text = await GetTextAsync(stream.PlaylistUrl, room.Url, null, null, null, ct);
                if (text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
                {
                    variants = ParseMasterPlaylist(text, stream.PlaylistUrl);
                    if (variants.Count == 0 && text.Contains("#EXTINF", StringComparison.Ordinal))
                    {
                        variants.Add(new HlsVariant { Url = stream.PlaylistUrl });
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                variants = [];
            }
        }

        if (variants.Count == 0)
        {
            return new RoomCheckResult(false, 0);
        }

        var selected = SelectVariant(variants, targetHeight) ?? variants[0];
        // Keep a master playlist URL so the player/proxy can adapt the live feed quality.
        var playbackUrl = !string.IsNullOrWhiteSpace(stream.PlaylistUrl)
            ? stream.PlaylistUrl
            : (SelectVariant(variants, 0) ?? selected).Url;
        return new RoomCheckResult(true, selected.Height) { PlaybackUrl = playbackUrl };
    }

    public async Task<string?> GetThumbnailAsync(RoomInfo room, CancellationToken ct = default)
    {
        try
        {
            var html = await GetTextAsync(room.Url, room.Url, null, null, null, ct);
            if (room.SiteId == "stripchat")
            {
                var info = ExtractStripchatStateFromHtml(html);
                if (!string.IsNullOrEmpty(info?.Poster))
                {
                    return info.Poster;
                }
            }

            var match = MetaImageRegex.Match(html);
            if (!match.Success)
            {
                match = MetaImageReverseRegex.Match(html);
            }

            if (match.Success)
            {
                var url = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
                if (IsHttpUrl(url))
                {
                    return url;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // A thumbnail is optional.
        }

        return null;
    }

    public static HlsVariant? SelectVariant(IReadOnlyList<HlsVariant> variants, uint targetHeight)
    {
        if (variants.Count == 0)
        {
            return null;
        }

        if (targetHeight == 0)
        {
            return variants
                .OrderByDescending(variant => variant.Height)
                .ThenByDescending(variant => variant.Bandwidth)
                .First();
        }

        var sized = variants.Where(variant => variant.Height > 0).ToList();
        if (sized.Count == 0)
        {
            return SelectVariant(variants, 0);
        }

        var below = sized.Where(variant => variant.Height <= targetHeight).ToList();
        if (below.Count > 0)
        {
            return below
                .OrderByDescending(variant => variant.Height)
                .ThenByDescending(variant => variant.Bandwidth)
                .First();
        }

        return sized
            .OrderBy(variant => variant.Height)
            .ThenByDescending(variant => variant.Bandwidth)
            .First();
    }

    public static List<HlsVariant> ParseMasterPlaylist(string text, string baseUrl)
    {
        var variants = new List<HlsVariant>();
        ulong bandwidth = 0;
        uint width = 0;
        uint height = 0;
        var hasPending = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = line["#EXT-X-STREAM-INF:".Length..];
                bandwidth = 0;
                width = 0;
                height = 0;
                var bandwidthMatch = BandwidthRegex.Match(attrs);
                if (bandwidthMatch.Success)
                {
                    ulong.TryParse(bandwidthMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out bandwidth);
                }

                var resolutionMatch = ResolutionRegex.Match(attrs);
                if (resolutionMatch.Success)
                {
                    uint.TryParse(resolutionMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out width);
                    uint.TryParse(resolutionMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
                }

                hasPending = true;
                continue;
            }

            if (line[0] == '#')
            {
                continue;
            }

            if (hasPending)
            {
                var url = ResolveUrl(baseUrl, line);
                if (IsHttpUrl(url))
                {
                    variants.Add(new HlsVariant { Url = url, Width = width, Height = height, Bandwidth = bandwidth });
                }

                hasPending = false;
            }
        }

        return variants;
    }

    private async Task<ResolvedStream?> ResolveCoreAsync(RoomInfo room, CancellationToken ct) => room.SiteId switch
    {
        "stripchat" => await ResolveStripchatAsync(room, ct),
        "chaturbate" => await ResolveChaturbateAsync(room, ct),
        "bongacams" => await ResolveBongaCamsAsync(room, ct),
        "cam4" => await ResolveCam4Async(room, ct),
        "camsoda" => await ResolveCamSodaAsync(room, ct),
        "dreamcam" => await ResolveDreamcamAsync(room, ct),
        "flirt4free" => await ResolveFlirt4FreeAsync(room, ct),
        "streamate" => await ResolveStreamateAsync(room, ct),
        "xlovecam" => await ResolveXLoveCamAsync(room, ct),
        "myfreecams" => await ResolveMyFreeCamsAsync(room, ct),
        "fc2live" => await ResolveFc2LiveAsync(room, ct),
        _ => null,
    };

    private sealed record ResolvedStream(string PlaylistUrl = "")
    {
        public List<HlsVariant> Variants { get; init; } = [];
    }

    private sealed record StripchatInfo(
        string ModelId,
        string StreamName,
        string Username,
        string Name,
        bool IsLive,
        string Status,
        string HlsStreamHost,
        string Poster);

    private async Task<ResolvedStream?> ResolveStripchatAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://stripchat.com");
        var pageUrl = GetRoomPageUrl(room, baseUrl);
        StripchatInfo? info = null;
        var html = string.Empty;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                html = await GetTextAsync(
                    pageUrl,
                    $"{baseUrl}/",
                    null,
                    null,
                    "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                html = string.Empty;
            }

            if (html.Contains("__PRELOADED_STATE__", StringComparison.Ordinal))
            {
                break;
            }

            if (attempt < 2)
            {
                await Task.Delay(400, ct);
            }
        }

        info = ExtractStripchatStateFromHtml(html);
        if (info is not null &&
            !string.IsNullOrWhiteSpace(info.Username) &&
            !string.Equals(info.Username.Trim(), room.Name, StringComparison.OrdinalIgnoreCase))
        {
            info = null;
        }

        if (info is null)
        {
            info = await ResolveStripchatListAsync(room.Name, baseUrl, ct);
        }

        if (info is null || !info.IsLive)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(info.Status) && !string.Equals(info.Status, "public", StringComparison.Ordinal))
        {
            return null;
        }

        if (string.IsNullOrEmpty(info.ModelId) && string.IsNullOrEmpty(info.StreamName))
        {
            return null;
        }

        var master = BuildStripchatMasterUrl(info);
        return string.IsNullOrEmpty(master) ? null : new ResolvedStream(master);
    }

    private async Task<StripchatInfo?> ResolveStripchatListAsync(string roomName, string baseUrl, CancellationToken ct)
    {
        foreach (var tag in new[] { "girls", "couples", "trans", "men" })
        {
            try
            {
                using var doc = await GetJsonAsync(
                    $"{baseUrl}/api/front/v2/models?limit=50&offset=0&primaryTag={tag}",
                    HttpMethod.Get,
                    null,
                    null,
                    null,
                    "application/json",
                    ct);
                if (!Json.Arr(Json.Prop(doc.RootElement, "blocks"), out var blocks))
                {
                    continue;
                }

                foreach (var block in blocks.EnumerateArray())
                {
                    if (!Json.Arr(Json.Prop(block, "models"), out var models))
                    {
                        continue;
                    }

                    foreach (var model in models.EnumerateArray())
                    {
                        if (!string.Equals(Json.Str(model, "username"), roomName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        return new StripchatInfo(
                            Json.Id(Json.Prop(model, "id")),
                            string.Empty,
                            Json.Str(model, "username"),
                            Json.Str(model, "name"),
                            Json.Bool(model, "isLive"),
                            Json.Str(model, "status"),
                            "doppiocdn.com",
                            Json.FirstHttpString(
                                Json.Prop(model, "avatarUrlThumb"),
                                Json.Prop(model, "previewUrlThumbBig"),
                                Json.Prop(model, "avatarUrl"),
                                Json.Prop(model, "previewUrl"),
                                Json.Prop(model, "previewUrlThumbSmall")));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try the next category.
            }
        }

        return null;
    }

    private static StripchatInfo? ExtractStripchatStateFromHtml(string html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return null;
        }

        foreach (Match match in StripchatStateMarker.Matches(html))
        {
            var afterMarker = match.Index + match.Length;
            var braceIndex = html.IndexOf('{', afterMarker);
            if (braceIndex < 0)
            {
                break;
            }

            if (html[afterMarker..braceIndex].Trim().Length != 0)
            {
                continue;
            }

            var stateText = ExtractBalancedAt(html, braceIndex);
            if (string.IsNullOrEmpty(stateText))
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(stateText);
                var root = doc.RootElement;
                var viewCam = Json.Prop(root, "viewCam");
                var model = viewCam is { } cam ? Json.Prop(cam, "model") : null;
                if (model is not { } modelElement || modelElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var config = Json.Prop(root, "configV3");
                var initialCommon = config is { } cfg ? Json.Prop(cfg, "initialCommon") : null;
                var statics = config is { } cfg2 ? Json.Prop(cfg2, "static") : null;
                var host = string.Empty;
                if (initialCommon is { } common && !string.IsNullOrWhiteSpace(Json.Str(common, "hlsStreamHost")))
                {
                    host = Json.Str(common, "hlsStreamHost").Trim();
                }
                else if (statics is { } @static && !string.IsNullOrWhiteSpace(Json.Str(@static, "hlsStreamHost")))
                {
                    host = Json.Str(@static, "hlsStreamHost").Trim();
                }
                else if (initialCommon is { } common2 && !string.IsNullOrWhiteSpace(Json.Str(common2, "defaultHlsStreamHost")))
                {
                    host = Json.Str(common2, "defaultHlsStreamHost").Trim();
                }

                return new StripchatInfo(
                    Json.Id(Json.Prop(modelElement, "id")),
                    Json.Str(viewCam!.Value, "streamName").Trim(),
                    Json.Str(modelElement, "username"),
                    Json.Str(modelElement, "name"),
                    Json.Bool(modelElement, "isLive"),
                    Json.Str(modelElement, "status"),
                    host,
                    Json.FirstHttpString(
                        Json.Prop(modelElement, "avatarUrlThumb"),
                        Json.Prop(modelElement, "previewUrlThumbBig"),
                        Json.Prop(modelElement, "avatarUrl"),
                        Json.Prop(modelElement, "previewUrl"),
                        Json.Prop(modelElement, "previewUrlThumbSmall")));
            }
            catch (JsonException)
            {
                // Minified code can contain the marker; keep looking.
            }
        }

        return null;
    }

    private static string BuildStripchatMasterUrl(StripchatInfo info)
    {
        var streamName = !string.IsNullOrEmpty(info.ModelId) ? info.ModelId : info.StreamName;
        if (string.IsNullOrEmpty(streamName))
        {
            return string.Empty;
        }

        var host = info.HlsStreamHost.Trim();
        if (string.IsNullOrEmpty(host) ||
            !Regex.IsMatch(host, @"^[A-Za-z0-9.-]+$") ||
            host.StartsWith('.') ||
            host.EndsWith('.') ||
            host.Contains("..", StringComparison.Ordinal))
        {
            host = "doppiocdn.com";
        }

        var encoded = Uri.EscapeDataString(streamName);
        return $"https://edge-hls.{host}/hls/{encoded}/master/{encoded}_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0";
    }

    private async Task<ResolvedStream?> ResolveChaturbateAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://chaturbate.com");
        using var doc = await GetJsonAsync(
            $"{baseUrl}/get_edge_hls_url_ajax/",
            HttpMethod.Post,
            $"room_slug={Uri.EscapeDataString(room.Name)}&bandwidth=high",
            "application/x-www-form-urlencoded; charset=UTF-8",
            GetRoomPageUrl(room, baseUrl),
            "application/json, text/javascript, */*; q=0.01",
            ct,
            request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        var root = doc.RootElement;
        if (Json.Bool(Json.Prop(root, "success")) == false)
        {
            return null;
        }

        var status = Json.Str(root, "room_status");
        var url = Json.Str(root, "url");
        if (string.Equals(status, "public", StringComparison.OrdinalIgnoreCase) && IsHttpUrl(url))
        {
            return new ResolvedStream(url);
        }

        return null;
    }

    private async Task<ResolvedStream?> ResolveBongaCamsAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://bongacams.com");
        using var doc = await GetJsonAsync(
            $"{baseUrl}/tools/amf.php",
            HttpMethod.Post,
            $"method=getRoomData&args%5B%5D={Uri.EscapeDataString(room.Name)}&args%5B%5D=false",
            "application/x-www-form-urlencoded; charset=UTF-8",
            GetRoomPageUrl(room, baseUrl),
            "application/json, text/javascript, */*; q=0.01",
            ct,
            request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Json.Str(root, "status") == "error")
        {
            return null;
        }

        var username = room.Name;
        var performer = Json.Prop(root, "performerData");
        if (performer is { ValueKind: JsonValueKind.Object } performerElement)
        {
            var performerName = Json.Str(performerElement, "username");
            if (!string.IsNullOrEmpty(performerName))
            {
                username = performerName;
            }

            var showType = Json.Str(performerElement, "showType");
            if (showType is "private" or "group")
            {
                return null;
            }
        }

        var local = Json.Prop(root, "localData");
        var server = local is { } localElement
            ? NormalizeServerUrl(Json.Str(localElement, "videoServerUrl"))
            : string.Empty;
        if (string.IsNullOrEmpty(server))
        {
            return null;
        }

        return new ResolvedStream($"{server}/hls/stream_{username}/playlist.m3u8");
    }

    private async Task<ResolvedStream?> ResolveCam4Async(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://www.cam4.com");
        using var doc = await GetJsonAsync(
            $"{baseUrl}/rest/v1.0/profile/{Uri.EscapeDataString(room.Name)}/streamInfo",
            HttpMethod.Get,
            null,
            null,
            GetRoomPageUrl(room, baseUrl),
            "application/json",
            ct);
        var url = Json.Str(doc.RootElement, "cdnURL");
        return IsHttpUrl(url) ? new ResolvedStream(url) : null;
    }

    private async Task<ResolvedStream?> ResolveCamSodaAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://camsoda.com");
        var guest = $"guest_{Random.Shared.Next(10000, 100000)}";
        using var doc = await GetJsonAsync(
            $"{baseUrl}/api/v1/video/vtoken/{Uri.EscapeDataString(room.Name)}?username={guest}",
            HttpMethod.Get,
            null,
            null,
            GetRoomPageUrl(room, baseUrl),
            "application/json",
            ct);
        var root = doc.RootElement;
        var streamName = Json.Str(root, "stream_name");
        if (string.IsNullOrEmpty(streamName) || !Json.Arr(Json.Prop(root, "edge_servers"), out var servers))
        {
            return null;
        }

        var token = Json.Str(root, "token");
        foreach (var raw in servers.EnumerateArray())
        {
            if (raw.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(raw.GetString()))
            {
                continue;
            }

            var server = NormalizeServerUrl(raw.GetString() ?? string.Empty);
            if (string.IsNullOrEmpty(server))
            {
                continue;
            }

            var url = $"{server}/{streamName}_v1/index.ll.m3u8?filter=tracks:v4v3v2v1a1a2&multitrack=true";
            if (!string.IsNullOrEmpty(token))
            {
                url += $"&token={token}";
            }

            return new ResolvedStream(url);
        }

        return null;
    }

    private async Task<ResolvedStream?> ResolveDreamcamAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://dreamcam.com");
        using var doc = await GetJsonAsync(
            $"https://bss.dreamcamtrue.com/api/clients/v1/broadcasts/models/{Uri.EscapeDataString(room.Name)}",
            HttpMethod.Get,
            null,
            null,
            GetRoomPageUrl(room, baseUrl),
            "application/json",
            ct);
        var root = doc.RootElement;
        var broadcastStatus = Json.Str(root, "broadcastStatus");
        if (!string.IsNullOrEmpty(broadcastStatus) && broadcastStatus != "public")
        {
            return null;
        }

        var variants = new List<HlsVariant>();
        if (Json.Arr(Json.Prop(root, "streams"), out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                if (Json.Str(stream, "streamType") != "video2D" ||
                    Json.Str(stream, "status") != "online")
                {
                    continue;
                }

                var url = Json.Str(stream, "url");
                if (!IsHttpUrl(url))
                {
                    continue;
                }

                variants.Add(new HlsVariant
                {
                    Url = url,
                    Width = Json.Dimension(Json.Prop(stream, "width") ?? Json.Prop(stream, "videoWidth")),
                    Height = Json.Dimension(Json.Prop(stream, "height") ?? Json.Prop(stream, "videoHeight")),
                    Bandwidth = Json.UInt(Json.Prop(stream, "bandwidth")),
                });
            }
        }

        return variants.Count > 0 ? new ResolvedStream { Variants = variants } : null;
    }

    private async Task<ResolvedStream?> ResolveFlirt4FreeAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://www.flirt4free.com");
        var page = await GetTextAsync(
            $"{baseUrl}/?model={Uri.EscapeDataString(room.Name)}",
            GetRoomPageUrl(room, baseUrl),
            null,
            null,
            "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            ct);
        var arrayText = ExtractJsonAfterMarker(page, "window.__homePageData__", '[');
        var modelId = string.Empty;
        if (!string.IsNullOrEmpty(arrayText))
        {
            try
            {
                using var doc = JsonDocument.Parse(arrayText);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var model in doc.RootElement.EnumerateArray())
                    {
                        if (string.Equals(Json.Str(model, "model_seo_name"), room.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            modelId = Json.Id(Json.Prop(model, "model_id"));
                            break;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                modelId = string.Empty;
            }
        }

        if (string.IsNullOrEmpty(modelId))
        {
            return null;
        }

        using var data = await GetJsonAsync(
            $"{baseUrl}/ws/chat/get-stream-urls.php?model_id={Uri.EscapeDataString(modelId)}",
            HttpMethod.Get,
            null,
            null,
            GetRoomPageUrl(room, baseUrl),
            "application/json",
            ct);
        var root = data.RootElement;
        var code = Json.Prop(root, "code") is { } codeElement && codeElement.ValueKind is JsonValueKind.Number or JsonValueKind.String
            ? Json.Int(codeElement, -1)
            : -1;
        if (code != 0 && code != -1)
        {
            return null;
        }

        var variants = new List<HlsVariant>();
        var body = Json.Prop(root, "data");
        if (body is { } bodyElement && Json.Arr(Json.Prop(bodyElement, "hls"), out var hls))
        {
            foreach (var entry in hls.EnumerateArray())
            {
                var url = Json.Str(entry, "url").Trim();
                if (url.StartsWith("//", StringComparison.Ordinal))
                {
                    url = "https:" + url;
                }
                else if (url.StartsWith('/'))
                {
                    url = baseUrl + url;
                }

                if (!IsHttpUrl(url))
                {
                    continue;
                }

                var quality = Json.Str(entry, "quality").Trim();
                var height = Json.Dimension(Json.Prop(entry, "height") ?? Json.Prop(entry, "videoHeight"));
                if (height == 0 && Regex.IsMatch(quality, @"^(\d{3,4})p$", RegexOptions.IgnoreCase))
                {
                    uint.TryParse(quality[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
                }

                variants.Add(new HlsVariant
                {
                    Url = url,
                    Width = Json.Dimension(Json.Prop(entry, "width") ?? Json.Prop(entry, "videoWidth")),
                    Height = height,
                    Bandwidth = Json.UInt(Json.Prop(entry, "bandwidth")),
                });
            }
        }

        return variants.Count > 0 ? new ResolvedStream { Variants = variants } : null;
    }

    private async Task<ResolvedStream?> ResolveStreamateAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://streamate.com");
        using var doc = await GetJsonAsync(
            $"https://manifest-server.naiadsystems.com/live/s:{Uri.EscapeDataString(room.Name)}.json?last=load&format=mp4-hls",
            HttpMethod.Get,
            null,
            "application/json",
            GetRoomPageUrl(room, baseUrl),
            "application/json",
            ct,
            request =>
            {
                request.Headers.TryAddWithoutValidation("Origin", baseUrl);
            });
        var formats = Json.Prop(doc.RootElement, "formats");
        var hls = formats is { } formatsElement ? Json.Prop(formatsElement, "mp4-hls") : null;
        if (hls is not { } hlsElement || !Json.Arr(Json.Prop(hlsElement, "encodings"), out var encodings))
        {
            return null;
        }

        var variants = new List<HlsVariant>();
        foreach (var encoding in encodings.EnumerateArray())
        {
            var location = Json.Str(encoding, "location");
            if (!IsHttpUrl(location))
            {
                continue;
            }

            variants.Add(new HlsVariant
            {
                Url = location,
                Width = Json.Dimension(Json.Prop(encoding, "videoWidth")),
                Height = Json.Dimension(Json.Prop(encoding, "videoHeight")),
                Bandwidth = Json.UInt(Json.Prop(encoding, "bandwidth")),
            });
        }

        return variants.Count > 0 ? new ResolvedStream { Variants = variants } : null;
    }

    private async Task<ResolvedStream?> ResolveXLoveCamAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://www.xlovecam.com");
        foreach (var locale in new[] { "hu", "en" })
        {
            try
            {
                using var listDoc = await GetJsonAsync(
                    $"{baseUrl}/{locale}/performerAction/onlineList",
                    HttpMethod.Post,
                    $"config%5Bnickname%5D={Uri.EscapeDataString(room.Name)}" +
                    "&config%5Bfavorite%5D=0&config%5Brecent%5D=0&config%5Bvip%5D=0" +
                    "&config%5Bsort%5D%5Bid%5D=35&offset%5Bfrom%5D=0&offset%5Blength%5D=35" +
                    "&origin=filter-chg&stat=0",
                    "application/x-www-form-urlencoded; charset=UTF-8",
                    GetRoomPageUrl(room, baseUrl),
                    "application/json, text/javascript, */*; q=0.01",
                    ct,
                    request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
                var content = Json.Prop(listDoc.RootElement, "content");
                if (content is not { } contentElement ||
                    !Json.Arr(Json.Prop(contentElement, "performerList"), out var performers))
                {
                    continue;
                }

                var performerId = string.Empty;
                foreach (var performer in performers.EnumerateArray())
                {
                    if (string.Equals(Json.Str(performer, "nickname"), room.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        performerId = Json.Id(Json.Prop(performer, "id"));
                        break;
                    }
                }

                if (string.IsNullOrEmpty(performerId))
                {
                    continue;
                }

                using var roomDoc = await GetJsonAsync(
                    $"{baseUrl}/{locale}/performerAction/getPerformerRoom",
                    HttpMethod.Post,
                    $"performerId={Uri.EscapeDataString(performerId)}",
                    "application/x-www-form-urlencoded; charset=UTF-8",
                    GetRoomPageUrl(room, baseUrl),
                    "application/json, text/javascript, */*; q=0.01",
                    ct,
                    request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
                var roomContent = Json.Prop(roomDoc.RootElement, "content");
                var performerElement = roomContent is { } rc ? Json.Prop(rc, "performer") : null;
                if (performerElement is not { ValueKind: JsonValueKind.Object } performerObj)
                {
                    continue;
                }

                if (Json.Prop(performerObj, "enabled") is { ValueKind: JsonValueKind.False })
                {
                    return null;
                }

                if (Json.Int(Json.Prop(performerObj, "online"), 0) != 1)
                {
                    return null;
                }

                var url = Json.Str(performerObj, "hlsPlaylistFree");
                return IsHttpUrl(url) ? new ResolvedStream(url) : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try the next locale.
            }
        }

        return null;
    }

    private async Task<ResolvedStream?> ResolveMyFreeCamsAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://www.myfreecams.com");
        using var configDoc = await GetJsonAsync(
            $"{baseUrl}/_js/serverconfig.js",
            HttpMethod.Get,
            null,
            null,
            null,
            "application/javascript, application/json, */*",
            ct);
        var config = configDoc.RootElement;
        if (config.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var servers = new List<string>();
        if (Json.Arr(Json.Prop(config, "chat_servers"), out var chatServers))
        {
            foreach (var chatServer in chatServers.EnumerateArray())
            {
                if (chatServer.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(chatServer.GetString()))
                {
                    servers.Add(chatServer.GetString()!);
                }
            }
        }

        if (servers.Count == 0)
        {
            return null;
        }

        for (var index = servers.Count - 1; index > 0; index--)
        {
            var swap = Random.Shared.Next(index + 1);
            (servers[index], servers[swap]) = (servers[swap], servers[index]);
        }

        await using var connection = await ConnectBestAsync(
            servers.Where(server => !string.IsNullOrWhiteSpace(server))
                .Take(8)
                .Select(server => $"wss://{server}.myfreecams.com/fcsl"),
            ct);
        if (connection is null)
        {
            return null;
        }

        await connection.SendAsync("hello fcserver\n\0", ct);
        var hex = "0123456789abcdef";
        var tokenBuilder = new StringBuilder(32);
        for (var index = 0; index < 32; index++)
        {
            tokenBuilder.Append(hex[Random.Shared.Next(16)]);
        }

        await connection.SendAsync($"1 0 0 20071025 0 {tokenBuilder}@guest:guest\n", ct);

        var buffer = string.Empty;
        var payload = string.Empty;
        for (var iteration = 0; iteration < 80 && payload.Length == 0; iteration++)
        {
            var chunk = await connection.ReceiveTextAsync(8000, ct);
            if (chunk is null)
            {
                break;
            }

            buffer += chunk;
            while (true)
            {
                var space = buffer.IndexOf(' ');
                if (space < 7)
                {
                    break;
                }

                var header = buffer[..space];
                if (!int.TryParse(header[..6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) ||
                    !int.TryParse(header[6..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var type))
                {
                    buffer = buffer[(space + 1)..];
                    continue;
                }

                if (length <= 0 || buffer.Length < 6 + length)
                {
                    break;
                }

                var message = buffer.Substring(6, length);
                buffer = buffer[(6 + length)..];
                if (type == 1)
                {
                    await connection.SendAsync($"10 0 0 20 0 {room.Name}\n", ct);
                }
                else if (type == 10)
                {
                    payload = message;
                    break;
                }
            }
        }

        if (payload.Length == 0)
        {
            return null;
        }

        string jsonText;
        try
        {
            jsonText = Uri.UnescapeDataString(payload);
        }
        catch (UriFormatException)
        {
            jsonText = payload;
        }

        var open = jsonText.IndexOf('{');
        if (open < 0)
        {
            return null;
        }

        using var roomDoc = JsonDocument.Parse(jsonText[open..]);
        var data = roomDoc.RootElement;
        var status = Json.Int(Json.Prop(data, "vs"), -1);
        if (status != 0 && status != 90)
        {
            return null;
        }

        var uid = Json.Int(Json.Prop(data, "uid"), 0);
        var user = Json.Prop(data, "u");
        if (uid <= 0 || user is not { ValueKind: JsonValueKind.Object } userObj)
        {
            return null;
        }

        var camserv = Json.Int(Json.Prop(userObj, "camserv"), 0);
        if (camserv <= 0)
        {
            return null;
        }

        var key = camserv.ToString(CultureInfo.InvariantCulture);
        var server = string.Empty;
        var isWzobs = false;
        foreach (var sectionName in new[] { "h5video_servers", "wzobs_servers" })
        {
            var group = Json.Prop(config, sectionName);
            if (group is not { ValueKind: JsonValueKind.Object } groupObj)
            {
                continue;
            }

            var candidate = Json.Str(groupObj, key);
            if (!string.IsNullOrEmpty(candidate))
            {
                server = candidate;
                isWzobs = sectionName == "wzobs_servers";
                break;
            }
        }

        if (string.IsNullOrEmpty(server))
        {
            return null;
        }

        var videoId = 100000000 + uid;
        var prefix = isWzobs ? "mfc_a_" : "mfc_";
        return new ResolvedStream($"https://{server}.myfreecams.com/NxServer/ngrp:{prefix}{videoId}.f4v_mobile/playlist.m3u8");
    }

    private async Task<ResolvedStream?> ResolveFc2LiveAsync(RoomInfo room, CancellationToken ct)
    {
        var baseUrl = GetSiteBaseUrl(room, "https://live.fc2.com");
        var pageUrl = GetRoomPageUrl(room, baseUrl);
        using var memberDoc = await GetJsonAsync(
            $"{baseUrl}/api/memberApi.php",
            HttpMethod.Post,
            $"channel=1&profile=1&user=1&streamid={Uri.EscapeDataString(room.Name)}",
            "application/x-www-form-urlencoded; charset=UTF-8",
            pageUrl,
            "application/json, text/javascript, */*; q=0.01",
            ct,
            request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        var memberData = Json.Prop(memberDoc.RootElement, "data");
        var channel = memberData is { } md ? Json.Prop(md, "channel_data") : null;
        if (channel is not { ValueKind: JsonValueKind.Object } channelObj)
        {
            return null;
        }

        var version = Json.Str(channelObj, "version");
        if (string.IsNullOrEmpty(version))
        {
            return null;
        }

        using var controlDoc = await GetJsonAsync(
            $"{baseUrl}/api/getControlServer.php",
            HttpMethod.Post,
            $"channel_id={Uri.EscapeDataString(room.Name)}" +
            $"&mode=play&orz=&channel_version={Uri.EscapeDataString(version)}" +
            "&client_version=2.1.0%0A%20%5B1%5D&client_type=pc&client_app=browser_hls&ipv6=",
            "application/x-www-form-urlencoded; charset=UTF-8",
            pageUrl,
            "application/json, text/javascript, */*; q=0.01",
            ct,
            request => request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest"));
        var controlRoot = controlDoc.RootElement;
        var controlToken = Json.Str(controlRoot, "control_token");
        var socketUrl = Json.Str(controlRoot, "url");
        if (string.IsNullOrEmpty(controlToken) || string.IsNullOrEmpty(socketUrl))
        {
            return null;
        }

        await using var connection = await ConnectBestAsync(
            [$"{socketUrl}?control_token={Uri.EscapeDataString(controlToken)}"],
            ct);
        if (connection is null)
        {
            return null;
        }

        var ready = false;
        for (var index = 0; index < 30; index++)
        {
            var message = await connection.ReceiveTextAsync(8000, ct);
            if (message is null)
            {
                break;
            }

            if (message.Contains("connect_complete", StringComparison.Ordinal))
            {
                ready = true;
                break;
            }
        }

        if (!ready)
        {
            return null;
        }

        await connection.SendAsync("{\"name\":\"get_hls_information\",\"arguments\":{},\"id\":1}", ct);
        var response = string.Empty;
        for (var index = 0; index < 40; index++)
        {
            var message = await connection.ReceiveTextAsync(8000, ct);
            if (message is null)
            {
                break;
            }

            if (message.Contains("\"name\":\"_response_\"", StringComparison.Ordinal))
            {
                response = message;
                break;
            }
        }

        if (response.Length == 0)
        {
            return null;
        }

        using var responseDoc = JsonDocument.Parse(response);
        var arguments = Json.Prop(responseDoc.RootElement, "arguments");
        if (arguments is not { } args || !Json.Arr(Json.Prop(args, "playlists"), out var playlists))
        {
            return null;
        }

        var masterUrl = string.Empty;
        var variants = new List<HlsVariant>();
        foreach (var entry in playlists.EnumerateArray())
        {
            var url = Json.Str(entry, "url");
            if (!IsHttpUrl(url))
            {
                continue;
            }

            if (url.Contains("master_playlist", StringComparison.Ordinal))
            {
                masterUrl = url;
                break;
            }

            var quality = Json.Str(entry, "quality").Trim();
            var height = Json.Dimension(Json.Prop(entry, "height") ?? Json.Prop(entry, "videoHeight"));
            if (height == 0 && Regex.IsMatch(quality, @"^(\d{3,4})p$", RegexOptions.IgnoreCase))
            {
                uint.TryParse(quality[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height);
            }

            variants.Add(new HlsVariant
            {
                Url = url,
                Width = Json.Dimension(Json.Prop(entry, "width") ?? Json.Prop(entry, "videoWidth")),
                Height = height,
                Bandwidth = Json.UInt(Json.Prop(entry, "bandwidth")),
            });
        }

        if (!string.IsNullOrEmpty(masterUrl))
        {
            return new ResolvedStream(masterUrl);
        }

        return variants.Count > 0 ? new ResolvedStream { Variants = variants } : null;
    }

    private async Task<JsonDocument> GetJsonAsync(
        string url,
        HttpMethod method,
        string? body,
        string? contentType,
        string? referer,
        string? accept,
        CancellationToken ct,
        Action<HttpRequestMessage>? configure = null)
    {
        var text = await SendTextInternalAsync(url, method, body, contentType, referer, null, accept, configure, ct);
        return JsonDocument.Parse(text);
    }

    private Task<string> GetTextAsync(
        string url,
        string? referer,
        string? origin,
        string? unused,
        string? accept,
        CancellationToken ct)
        => SendTextInternalAsync(url, HttpMethod.Get, null, null, referer, origin, accept, null, ct);

    private async Task<string> SendTextInternalAsync(
        string url,
        HttpMethod method,
        string? body,
        string? contentType,
        string? referer,
        string? origin,
        string? accept,
        Action<HttpRequestMessage>? configure,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FetchTimeoutMs);
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            if (!string.IsNullOrEmpty(contentType))
            {
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            }
        }

        if (!string.IsNullOrEmpty(referer))
        {
            request.Headers.TryAddWithoutValidation("Referer", referer);
        }

        if (!string.IsNullOrEmpty(origin))
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (!string.IsNullOrEmpty(accept))
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        configure?.Invoke(request);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static async Task<WebSocketChannel?> ConnectBestAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                continue;
            }

            try
            {
                var channel = new WebSocketChannel(new ClientWebSocket());
                await channel.ConnectAsync(uri, WebSocketTimeoutMs, ct);
                return channel;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try the next server.
            }
        }

        return null;
    }

    private sealed class WebSocketChannel : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket;
        private readonly CancellationTokenSource _lifetime = new();

        public WebSocketChannel(ClientWebSocket socket)
        {
            _socket = socket;
        }

        public async Task ConnectAsync(Uri uri, int timeoutMs, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            timeout.CancelAfter(timeoutMs);
            await _socket.ConnectAsync(uri, timeout.Token);
        }

        public async Task SendAsync(string text, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            timeout.CancelAfter(FetchTimeoutMs);
            var bytes = Encoding.UTF8.GetBytes(text);
            await _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token);
        }

        public async Task<string?> ReceiveTextAsync(int timeoutMs, CancellationToken ct)
        {
            if (_socket.State != WebSocketState.Open)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            timeout.CancelAfter(timeoutMs);
            try
            {
                using var stream = new MemoryStream();
                var buffer = new byte[8192];
                while (true)
                {
                    var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return null;
                    }

                    stream.Write(buffer, 0, result.Count);
                    if (result.EndOfMessage)
                    {
                        return Encoding.UTF8.GetString(stream.ToArray());
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (WebSocketException)
            {
                return null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    using var timeout = new CancellationTokenSource(1000);
                    await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token);
                }
            }
            catch
            {
                // Closing is best effort.
            }

            _lifetime.Cancel();
            _socket.Dispose();
            _lifetime.Dispose();
        }
    }

    private static SiteDefinition? FindSiteByHost(string hostname)
    {
        var host = hostname.ToLowerInvariant().TrimEnd('.');
        foreach (var site in Sites)
        {
            foreach (var suffix in site.Hosts)
            {
                if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal))
                {
                    return site;
                }
            }
        }

        return null;
    }

    private static string ExtractRoomName(Uri uri, SiteDefinition site)
    {
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment =>
            {
                try
                {
                    return Uri.UnescapeDataString(segment);
                }
                catch (UriFormatException)
                {
                    return segment;
                }
            })
            .ToList();

        if (site.Id == "fc2live")
        {
            foreach (var segment in segments)
            {
                if (segment.All(char.IsAsciiDigit) && segment.Length > 0)
                {
                    return segment;
                }
            }

            return string.Empty;
        }

        for (var index = segments.Count - 1; index >= 0; index--)
        {
            if (!GenericRoomSegments.Contains(segments[index].ToLowerInvariant()))
            {
                return segments[index];
            }
        }

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]).ToLowerInvariant();
            if (key is "model" or "b" or "username" or "name" or "nick" && parts.Length == 2 && parts[1].Length > 0)
            {
                return Uri.UnescapeDataString(parts[1]);
            }
        }

        var fragment = uri.Fragment.TrimStart('#');
        return fragment.Length > 0 ? Uri.UnescapeDataString(fragment) : string.Empty;
    }

    private static string ExtractBalancedAt(string text, int openIndex)
    {
        if (openIndex < 0 || openIndex >= text.Length)
        {
            return string.Empty;
        }

        var open = text[openIndex];
        if (open != '{' && open != '[')
        {
            return string.Empty;
        }

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var index = openIndex; index < text.Length; index++)
        {
            var ch = text[index];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{' || ch == '[')
            {
                depth++;
            }
            else if (ch == '}' || ch == ']')
            {
                depth--;
                if (depth == 0)
                {
                    return text[openIndex..(index + 1)];
                }
            }
        }

        return string.Empty;
    }

    private static string ExtractJsonAfterMarker(string text, string marker, char openChar)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var markerIndex = text.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return string.Empty;
        }

        var openIndex = text.IndexOf(openChar, markerIndex + marker.Length);
        return openIndex < 0 ? string.Empty : ExtractBalancedAt(text, openIndex);
    }

    private static bool IsHttpUrl(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           (value.Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>Returns the scheme and host from the room link, or the site's default base URL.</summary>
    private static string GetSiteBaseUrl(RoomInfo room, string fallback)
        => TryGetPageUri(room, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : fallback;

    /// <summary>Returns the room page from the room link, or a page under the base URL.</summary>
    private static string GetRoomPageUrl(RoomInfo room, string baseUrl)
        => TryGetPageUri(room, out var uri)
            ? uri.AbsoluteUri
            : $"{baseUrl}/{Uri.EscapeDataString(room.Name)}";

    private static bool TryGetPageUri(RoomInfo room, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(room.Url, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrEmpty(parsed.Host))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static string NormalizeServerUrl(string? value)
    {
        var server = value?.Trim() ?? string.Empty;
        if (server.Length == 0)
        {
            return string.Empty;
        }

        if (server.StartsWith("//", StringComparison.Ordinal))
        {
            server = "https:" + server;
        }
        else if (!server.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                 !server.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            server = "https://" + server;
        }

        return server.TrimEnd('/');
    }

    private static string ResolveUrl(string baseUrl, string reference)
    {
        if (Uri.TryCreate(reference, UriKind.Absolute, out var absolute))
        {
            return absolute.AbsoluteUri;
        }

        return Uri.TryCreate(new Uri(baseUrl), reference, out var resolved) ? resolved.AbsoluteUri : reference;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            Http.Dispose();
        }
    }

    private static class Json
    {
        public static JsonElement? Prop(JsonElement element, string name)
        {
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value))
            {
                return value;
            }

            return null;
        }

        public static bool Arr(JsonElement? element, out JsonElement array)
        {
            if (element is { ValueKind: JsonValueKind.Array } value)
            {
                array = value;
                return true;
            }

            array = default;
            return false;
        }

        public static string Str(JsonElement element, string name) => Str(Prop(element, name));

        public static string Str(JsonElement? element)
        {
            if (element is not { } value)
            {
                return string.Empty;
            }

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? string.Empty,
                JsonValueKind.Number => value.GetRawText(),
                _ => string.Empty,
            };
        }

        public static string Id(JsonElement? element)
        {
            if (element is not { } value)
            {
                return string.Empty;
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                return value.GetString()?.Trim() ?? string.Empty;
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                if (value.TryGetUInt64(out var unsigned))
                {
                    return unsigned.ToString(CultureInfo.InvariantCulture);
                }

                if (value.TryGetDouble(out var number) && double.IsFinite(number))
                {
                    return Math.Truncate(number).ToString(CultureInfo.InvariantCulture);
                }
            }

            return string.Empty;
        }

        public static bool Bool(JsonElement element, string name)
            => Prop(element, name) is { ValueKind: JsonValueKind.True };

        public static bool? Bool(JsonElement? element)
            => element switch
            {
                { ValueKind: JsonValueKind.True } => true,
                { ValueKind: JsonValueKind.False } => false,
                _ => null,
            };

        public static uint Dimension(JsonElement? element)
        {
            if (element is not { } value)
            {
                return 0;
            }

            double number;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var numeric))
            {
                number = numeric;
            }
            else if (value.ValueKind == JsonValueKind.String &&
                     double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                number = parsed;
            }
            else
            {
                return 0;
            }

            return double.IsFinite(number) && number > 0
                ? (uint)Math.Round(number)
                : 0;
        }

        public static ulong UInt(JsonElement? element)
        {
            if (element is not { } value)
            {
                return 0;
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                if (value.TryGetUInt64(out var unsigned))
                {
                    return unsigned;
                }

                if (value.TryGetDouble(out var number) && double.IsFinite(number) && number > 0)
                {
                    return (ulong)Math.Round(number);
                }
            }
            else if (value.ValueKind == JsonValueKind.String &&
                     ulong.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            return 0;
        }

        public static int Int(JsonElement? element, int fallback)
        {
            if (element is not { } value)
            {
                return fallback;
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                if (value.TryGetInt32(out var integer))
                {
                    return integer;
                }

                if (value.TryGetDouble(out var number) && double.IsFinite(number))
                {
                    return (int)Math.Truncate(number);
                }
            }
            else if (value.ValueKind == JsonValueKind.String &&
                     double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                     double.IsFinite(parsed))
            {
                return (int)Math.Truncate(parsed);
            }

            return fallback;
        }

        public static string FirstHttpString(params JsonElement?[] values)
        {
            foreach (var value in values)
            {
                if (value is { ValueKind: JsonValueKind.String } element)
                {
                    var text = element.GetString();
                    if (IsHttpUrl(text))
                    {
                        return text!.Trim();
                    }
                }
            }

            return string.Empty;
        }
    }
}
