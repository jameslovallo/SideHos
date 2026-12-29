/*
 * SideHos site resolvers.
 *
 * Ports the room resolvers from ShowMo's SiteClient.cpp to JavaScript so the
 * extension can turn a supported room URL into its canonical HLS stream URL
 * instead of guessing from page/network noise. Everything here runs inside the
 * extension page and uses the extension's host permissions, so credentialed
 * same-site requests behave like the browser tab.
 */

(function () {
  "use strict";

  const FETCH_TIMEOUT_MS = 8000;
  const WS_TIMEOUT_MS = 12000;

  const SITE_DEFINITIONS = [
    { id: "chaturbate", name: "Chaturbate", hostSuffixes: ["chaturbate.com", "chaturbate.eu", "chaturbate.global"] },
    { id: "stripchat", name: "Stripchat", hostSuffixes: ["stripchat.com"] },
    { id: "cam4", name: "Cam4", hostSuffixes: ["cam4.com"] },
    { id: "camsoda", name: "CamSoda", hostSuffixes: ["camsoda.com"] },
    { id: "bongacams", name: "BongaCams", hostSuffixes: ["bongacams.com", "bongacams.net"] },
    { id: "flirt4free", name: "Flirt4Free", hostSuffixes: ["flirt4free.com"] },
    { id: "myfreecams", name: "MyFreeCams", hostSuffixes: ["myfreecams.com"] },
    { id: "streamate", name: "Streamate", hostSuffixes: ["streamate.com", "pornhublive.com"] },
    { id: "xlovecam", name: "XloveCam", hostSuffixes: ["xlovecam.com"] },
    { id: "dreamcam", name: "Dreamcam", hostSuffixes: ["dreamcam.com", "dreamcamtrue.com"] },
    {
      id: "fc2live",
      name: "FC2Live",
      hostSuffixes: ["live.fc2.com", "fc2.com"],
      roomNamePattern: /^[0-9]{1,12}$/,
    },
  ];

  const DEFAULT_ROOM_PATTERN = /^[A-Za-z0-9_.-]{1,64}$/;

  // ShowMo's room-name extraction skips these path segments, plus common
  // listing/static segments so opening the popup on a site's home or category
  // page does not treat the category as a room.
  const GENERIC_ROOM_SEGMENTS = new Set([
    "live", "models", "model", "cam", "cams", "chat", "content",
    "en", "de", "fr", "es", "it", "pt", "ru", "profile",
    "room", "rooms", "video", "videos", "home", "index",
    "girls", "guys", "couples", "trans", "tags", "tag", "search",
    "top", "new", "apps", "community", "support", "blog", "login",
    "register", "signup", "terms", "privacy", "dmca", "faq", "mobile",
    "download", "affiliate", "become-a-model", "streaming", "tokens",
    "stories", "photos", "categories", "category", "live-cams", "members",
    "pricing", "help", "contact", "about",
  ]);

  function isHttpUrl(value) {
    return typeof value === "string" && /^https?:\/\//i.test(value.trim());
  }

  function toId(value) {
    if (typeof value === "string") {
      return value.trim();
    }
    if (typeof value === "number" && Number.isFinite(value)) {
      return String(Math.trunc(value));
    }
    return "";
  }

  function toLower(value) {
    return typeof value === "string" ? value.toLowerCase() : "";
  }

  function firstHttpString(...values) {
    for (const value of values) {
      if (isHttpUrl(value)) {
        return value.trim();
      }
    }
    return "";
  }

  function normalizeServerUrl(value) {
    let server = typeof value === "string" ? value.trim() : "";
    if (!server) {
      return "";
    }
    if (server.startsWith("//")) {
      server = "https:" + server;
    } else if (!/^https?:\/\//i.test(server)) {
      server = "https://" + server;
    }
    return server.replace(/\/+$/, "");
  }

  function siteBaseUrl(room, fallback) {
    try {
      const parsed = new URL(room && room.url);
      if ((parsed.protocol === "http:" || parsed.protocol === "https:") && parsed.host) {
        return parsed.origin;
      }
    } catch {
      // Keep the default site URL.
    }
    return fallback;
  }

  function roomPageUrl(room, baseUrl) {
    try {
      const parsed = new URL(room && room.url);
      if ((parsed.protocol === "http:" || parsed.protocol === "https:") && parsed.host) {
        return parsed.href;
      }
    } catch {
      // Fall through to the base URL plus the room name.
    }
    return `${baseUrl}/${encodeURIComponent(room && room.name ? room.name : "")}`;
  }

  function findSiteByHost(hostname) {
    const host = toLower(hostname).replace(/\.$/, "");
    for (const site of SITE_DEFINITIONS) {
      for (const suffix of site.hostSuffixes) {
        if (host === suffix || (host.length > suffix.length && host.endsWith("." + suffix))) {
          return site;
        }
      }
    }
    return null;
  }

  function extractRoomNameFromUrl(pageUrl, site) {
    let parsed;
    try {
      parsed = new URL(pageUrl);
    } catch {
      return "";
    }

    const segments = parsed.pathname
      .split("/")
      .filter(Boolean)
      .map((segment) => {
        try {
          return decodeURIComponent(segment);
        } catch {
          return segment;
        }
      });

    if (site.id === "fc2live") {
      for (const segment of segments) {
        if (/^\d+$/.test(segment)) {
          return segment;
        }
      }
      return "";
    }

    for (let index = segments.length - 1; index >= 0; index -= 1) {
      if (!GENERIC_ROOM_SEGMENTS.has(segments[index].toLowerCase())) {
        return segments[index];
      }
    }

    for (const [key, value] of parsed.searchParams) {
      if (["model", "b", "username", "name", "nick"].includes(key.toLowerCase()) && value) {
        return value;
      }
    }

    const fragment = parsed.hash.startsWith("#") ? parsed.hash.slice(1) : parsed.hash;
    return fragment || "";
  }

  function parseRoomPage(pageUrl) {
    let parsed;
    try {
      parsed = new URL(pageUrl);
    } catch {
      return null;
    }
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      return null;
    }

    const site = findSiteByHost(parsed.hostname);
    if (!site) {
      return null;
    }

    const name = extractRoomNameFromUrl(parsed.href, site);
    const pattern = site.roomNamePattern || DEFAULT_ROOM_PATTERN;
    if (!name || !pattern.test(name)) {
      return null;
    }

    return { siteId: site.id, siteName: site.name, name, url: parsed.href };
  }

  function extractBalancedAt(text, openIndex) {
    if (openIndex < 0 || openIndex >= text.length) {
      return "";
    }
    const open = text[openIndex];
    if (open !== "{" && open !== "[") {
      return "";
    }

    let depth = 0;
    let inString = false;
    let escaped = false;
    for (let index = openIndex; index < text.length; index += 1) {
      const ch = text[index];
      if (inString) {
        if (escaped) {
          escaped = false;
        } else if (ch === "\\") {
          escaped = true;
        } else if (ch === '"') {
          inString = false;
        }
        continue;
      }
      if (ch === '"') {
        inString = true;
      } else if (ch === "{" || ch === "[") {
        depth += 1;
      } else if (ch === "}" || ch === "]") {
        depth -= 1;
        if (depth === 0) {
          return text.slice(openIndex, index + 1);
        }
      }
    }
    return "";
  }

  function extractJsonAfterMarker(text, marker, openChar) {
    if (typeof text !== "string" || !text) {
      return "";
    }
    const markerIndex = text.indexOf(marker);
    if (markerIndex < 0) {
      return "";
    }
    const openIndex = text.indexOf(openChar, markerIndex + marker.length);
    if (openIndex < 0) {
      return "";
    }
    return extractBalancedAt(text, openIndex);
  }

  function interpretStripchatState(state) {
    if (!state || typeof state !== "object") {
      return null;
    }
    const viewCam = state.viewCam;
    if (!viewCam || typeof viewCam !== "object") {
      return null;
    }
    const model = viewCam.model;
    if (!model || typeof model !== "object") {
      return null;
    }

    const config = state.configV3 && typeof state.configV3 === "object" ? state.configV3 : {};
    const initialCommon = config.initialCommon && typeof config.initialCommon === "object" ? config.initialCommon : null;
    const statics = config.static && typeof config.static === "object" ? config.static : null;
    let host = "";
    if (initialCommon && typeof initialCommon.hlsStreamHost === "string" && initialCommon.hlsStreamHost.trim()) {
      host = initialCommon.hlsStreamHost.trim();
    } else if (statics && typeof statics.hlsStreamHost === "string" && statics.hlsStreamHost.trim()) {
      host = statics.hlsStreamHost.trim();
    } else if (initialCommon && typeof initialCommon.defaultHlsStreamHost === "string" && initialCommon.defaultHlsStreamHost.trim()) {
      host = initialCommon.defaultHlsStreamHost.trim();
    }

    return {
      source: "stripchat",
      modelId: toId(model.id),
      streamName: typeof viewCam.streamName === "string" ? viewCam.streamName.trim() : "",
      username: typeof model.username === "string" ? model.username : "",
      name: typeof model.name === "string" ? model.name : "",
      isLive: model.isLive === true,
      status: typeof model.status === "string" ? model.status : "",
      hlsStreamHost: host,
      poster: firstHttpString(
        model.avatarUrlThumb,
        model.previewUrlThumbBig,
        model.avatarUrl,
        model.previewUrl,
        model.previewUrlThumbSmall,
      ),
    };
  }

  function extractStripchatStateFromHtml(html) {
    if (typeof html !== "string" || !html) {
      return null;
    }
    const marker = /__PRELOADED_STATE__\s*=/g;
    let match;
    while ((match = marker.exec(html)) !== null) {
      const afterMarker = match.index + match[0].length;
      const braceIndex = html.indexOf("{", afterMarker);
      if (braceIndex < 0) {
        break;
      }
      if (html.slice(afterMarker, braceIndex).trim() !== "") {
        continue;
      }
      const stateText = extractBalancedAt(html, braceIndex);
      if (!stateText) {
        continue;
      }
      try {
        const state = JSON.parse(stateText);
        const info = interpretStripchatState(state);
        if (info) {
          return info;
        }
      } catch {
        // Not valid JSON (for example minified code that mentions the marker);
        // keep looking for the real assignment.
      }
    }
    return null;
  }

  function buildStripchatMasterUrl(info) {
    const streamName = info.modelId || info.streamName;
    if (!streamName) {
      return "";
    }
    let host = typeof info.hlsStreamHost === "string" ? info.hlsStreamHost.trim() : "";
    if (!host || !/^[A-Za-z0-9.-]+$/.test(host) || host.startsWith(".") || host.endsWith(".") || host.includes("..")) {
      host = "doppiocdn.com";
    }
    const encoded = encodeURIComponent(streamName);
    return `https://edge-hls.${host}/hls/${encoded}/master/${encoded}_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0`;
  }

  /**
   * Recognises a StripChat Doppio CDN master/variant playlist URL and returns
   * the model id + stream host needed to reconstruct the canonical standard
   * master playlist. StripChat's browser player uses low-latency variants
   * whose URLs depend on query tokens; the canonical standard master stays
   * playable after the browser tab closes.
   */
  function parseStripchatCdnUrl(url) {
    if (!isHttpUrl(url)) {
      return null;
    }
    let parsed;
    try {
      parsed = new URL(url.trim());
    } catch {
      return null;
    }
    const hostMatch = /^(?:edge|media)-hls\.(.+)$/i.exec(parsed.hostname);
    if (!hostMatch) {
      return null;
    }
    const baseHost = hostMatch[1].toLowerCase().replace(/\.$/, "");
    if (!/(^|\.)doppiocdn\.(?:net|com)$/.test(baseHost)) {
      return null;
    }
    let pathMatch = /^\/hls\/([^/]+)\/master\/[^/]+\.m3u8$/i.exec(parsed.pathname);
    if (!pathMatch) {
      pathMatch = /^\/[^/]+\/([^/]+)\/[^/]+\.m3u8$/i.exec(parsed.pathname);
    }
    if (!pathMatch) {
      return null;
    }
    let modelId = "";
    try {
      modelId = decodeURIComponent(pathMatch[1]);
    } catch {
      modelId = pathMatch[1];
    }
    if (!/^[A-Za-z0-9_-]{1,64}$/.test(modelId)) {
      return null;
    }
    return { modelId, hlsStreamHost: baseHost };
  }

  function canonicalizeStripchatHlsUrl(url) {
    const info = parseStripchatCdnUrl(url);
    return info ? buildStripchatMasterUrl(info) : "";
  }

  function stripchatInfoFromScan(scan, room) {
    const info = scan && scan.site && scan.site.stripchat;
    if (!info || typeof info !== "object") {
      return null;
    }
    const username = typeof info.username === "string" ? info.username.trim() : "";
    // After an SPA navigation StripChat leaves the previous room's
    // __PRELOADED_STATE__ script in the document. Ignore that stale state when
    // it names a different room.
    if (username && toLower(username) !== toLower(room.name)) {
      return null;
    }
    return info;
  }

  function stripchatInfoFromObservedUrls(context, room) {
    const urlLists = [];
    const push = (value) => {
      if (typeof value === "string") {
        urlLists.push(value);
      } else if (value && typeof value === "object" && typeof value.url === "string") {
        urlLists.push(value.url);
      }
    };
    const scan = context && context.scan;
    if (scan) {
      if (Array.isArray(scan.playlists)) {
        scan.playlists.forEach(push);
      }
      if (Array.isArray(scan.resources)) {
        scan.resources.forEach(push);
      }
      if (Array.isArray(scan.videos)) {
        for (const video of scan.videos) {
          if (!video || typeof video !== "object") {
            continue;
          }
          push(video.url);
          if (Array.isArray(video.urls)) {
            video.urls.forEach(push);
          }
        }
      }
    }
    if (context && Array.isArray(context.candidates)) {
      context.candidates.forEach(push);
    }

    for (const url of urlLists) {
      const info = parseStripchatCdnUrl(url);
      if (info) {
        return {
          source: "stripchat",
          modelId: info.modelId,
          streamName: "",
          username: room.name,
          name: "",
          isLive: true,
          status: "public",
          hlsStreamHost: info.hlsStreamHost,
          poster: "",
        };
      }
    }
    return null;
  }

  function toDimension(value) {
    const number = Number(value);
    return Number.isFinite(number) && number > 0 ? Math.round(number) : 0;
  }

  function formatResolutionLabel(variant) {
    const height = toDimension(variant && variant.height);
    if (height > 0) {
      return `${height}p`;
    }
    const name = variant && typeof variant.name === "string" ? variant.name.trim() : "";
    if (name) {
      return name;
    }
    const bandwidth = Number(variant && variant.bandwidth);
    if (Number.isFinite(bandwidth) && bandwidth > 0) {
      return `${Math.round(bandwidth / 1000)} kbps`;
    }
    return "";
  }

  function titleWithResolution(baseTitle, variant) {
    const title = typeof baseTitle === "string" ? baseTitle : "";
    const label = formatResolutionLabel(variant);
    if (!label) {
      return title;
    }
    if (!title) {
      return label;
    }
    return title.includes(label) ? title : `${title} · ${label}`;
  }

  /**
   * Keeps one stream per resolution, preferring the highest bitrate for a
   * resolution (the same tie-break as ShowMo's SelectVariant for a height).
   */
  function dedupeResolutionVariants(variants) {
    const byResolution = new Map();
    const ordered = [];
    for (const variant of variants || []) {
      if (!variant || !isHttpUrl(variant.url)) {
        continue;
      }
      const url = variant.url.trim();
      const width = toDimension(variant.width);
      const height = toDimension(variant.height);
      const bandwidth = Number.isFinite(Number(variant.bandwidth)) && Number(variant.bandwidth) > 0
        ? Math.round(Number(variant.bandwidth))
        : 0;
      const name = typeof variant.name === "string" ? variant.name.trim() : "";
      const key = height > 0
        ? `h:${height}`
        : width > 0
          ? `w:${width}`
          : name
            ? `n:${name.toLowerCase()}`
            : `u:${url}`;
      const candidate = { ...variant, url, width, height, bandwidth, name };
      const existing = byResolution.get(key);
      if (!existing) {
        byResolution.set(key, candidate);
        ordered.push(candidate);
        continue;
      }
      if (bandwidth > existing.bandwidth) {
        const index = ordered.indexOf(existing);
        if (index >= 0) {
          ordered[index] = candidate;
        }
        byResolution.set(key, candidate);
      }
    }
    ordered.sort((a, b) => {
      const heightDiff = b.height - a.height;
      if (heightDiff !== 0) {
        return heightDiff;
      }
      const bandwidthDiff = b.bandwidth - a.bandwidth;
      return bandwidthDiff !== 0 ? bandwidthDiff : 0;
    });
    return ordered;
  }

  function buildResolvedStream(url, room, options = {}) {
    const width = toDimension(options.width);
    const height = toDimension(options.height);
    const bandwidth = Number.isFinite(Number(options.bandwidth)) && Number(options.bandwidth) > 0
      ? Math.round(Number(options.bandwidth))
      : 0;
    const baseTitle = options.baseTitle !== undefined
      ? options.baseTitle
      : (options.title || room.name || "");
    const stream = {
      url: url.trim(),
      kind: "hls",
      title: titleWithResolution(baseTitle, { width, height, bandwidth, name: options.name }),
      poster: options.poster || "",
      isLive: options.isLive !== false,
      referer: options.referer || room.url || "",
      headers: options.headers || {},
    };
    if (width > 0) {
      stream.width = width;
    }
    if (height > 0) {
      stream.height = height;
    }
    if (bandwidth > 0) {
      stream.bandwidth = bandwidth;
    }
    if (typeof options.name === "string" && options.name.trim()) {
      stream.name = options.name.trim();
    }
    return stream;
  }

  function makeResolved(url, room, options = {}) {
    if (!isHttpUrl(url)) {
      return { status: "error", detail: "The site did not return a playable HLS stream URL." };
    }
    const stream = buildResolvedStream(url, room, options);
    return { status: "resolved", stream, streams: [stream] };
  }

  function makeResolvedVariants(variants, room, options = {}) {
    const ordered = dedupeResolutionVariants(variants);
    if (ordered.length === 0) {
      return { status: "error", detail: "The site did not return a playable HLS stream URL." };
    }
    const baseTitle = options.title || room.name || "";
    const streams = ordered.map((variant) => buildResolvedStream(variant.url, room, {
      ...options,
      baseTitle,
      width: variant.width,
      height: variant.height,
      bandwidth: variant.bandwidth,
      name: variant.name,
    }));
    return { status: "resolved", stream: streams[0], streams };
  }

  async function request(url, options = {}) {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), FETCH_TIMEOUT_MS);
    try {
      const response = await fetch(url, {
        method: options.method || "GET",
        credentials: "include",
        cache: "no-store",
        redirect: "follow",
        headers: options.headers || {},
        body: options.body,
        signal: controller.signal,
      });
      if (!response.ok) {
        const error = new Error(`HTTP ${response.status}`);
        error.status = response.status;
        throw error;
      }
      return response;
    } finally {
      clearTimeout(timer);
    }
  }

  async function fetchText(url, options) {
    const response = await request(url, options);
    return response.text();
  }

  async function fetchJson(url, options) {
    const response = await request(url, options);
    return response.json();
  }

  async function resolveStripchatList(roomName, baseUrl = "https://stripchat.com") {
    // The listing endpoint rejects limit=100 (and 99+) with HTTP 400
    // "invalid 'limit' value" even though ShowMo's original resolver asked for
    // 100. It also ignores offset (every offset returns the same leading
    // models), so query each supported category once instead of walking
    // duplicate offset pages.
    const tags = ["girls", "couples", "trans", "men"];
    let succeeded = 0;
    let lastError = null;
    for (const tag of tags) {
      let data;
      try {
        data = await fetchJson(
          `${baseUrl}/api/front/v2/models?limit=50&offset=0&primaryTag=${tag}`,
          { headers: { Accept: "application/json" } },
        );
        succeeded += 1;
      } catch (error) {
        lastError = error;
        continue;
      }
      const blocks = data && Array.isArray(data.blocks) ? data.blocks : null;
      if (!blocks) {
        continue;
      }
      for (const block of blocks) {
        if (!block || typeof block !== "object" || !Array.isArray(block.models)) {
          continue;
        }
        for (const model of block.models) {
          if (!model || typeof model !== "object") {
            continue;
          }
          if (toLower(model.username) !== toLower(roomName)) {
            continue;
          }
          return {
            source: "stripchat",
            modelId: toId(model.id),
            streamName: "",
            username: typeof model.username === "string" ? model.username : roomName,
            name: typeof model.name === "string" ? model.name : "",
            isLive: model.isLive === true,
            status: typeof model.status === "string" ? model.status : "",
            hlsStreamHost: "doppiocdn.com",
            poster: firstHttpString(
              model.avatarUrlThumb,
              model.previewUrlThumbBig,
              model.avatarUrl,
              model.previewUrl,
              model.previewUrlThumbSmall,
            ),
          };
        }
      }
    }
    if (succeeded === 0 && lastError) {
      throw lastError;
    }
    return null;
  }

  function delay(ms) {
    return new Promise((resolve) => setTimeout(resolve, ms));
  }

  async function resolveStripchat(room, context) {
    const baseUrl = siteBaseUrl(room, "https://stripchat.com");
    let info = stripchatInfoFromScan(context && context.scan, room);

    if (!info) {
      // ShowMo retries the room page briefly because StripChat sometimes sends
      // a bot-check page before the real preloaded state.
      let html = "";
      for (let attempt = 0; attempt < 3; attempt += 1) {
        try {
          html = await fetchText(roomPageUrl(room, baseUrl), {
            headers: {
              Accept: "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
              Referer: `${baseUrl}/`,
            },
          });
        } catch {
          html = "";
        }
        if (html.includes("__PRELOADED_STATE__")) {
          break;
        }
        if (attempt < 2) {
          await delay(400);
        }
      }
      info = extractStripchatStateFromHtml(html);
      if (info && typeof info.username === "string" &&
          info.username.trim() &&
          toLower(info.username.trim()) !== toLower(room.name)) {
        info = null;
      }
    }

    if (!info) {
      // If the room page is blocked or the tab navigated client-side, the
      // page's own HLS traffic (captured by the background/content scripts)
      // still carries the model id. Prefer that over the incomplete listing.
      info = stripchatInfoFromObservedUrls(context, room);
    }

    if (!info) {
      try {
        info = await resolveStripchatList(room.name, baseUrl);
      } catch {
        return { status: "error", detail: "Could not reach StripChat for this room." };
      }
      if (!info) {
        return { status: "not-found" };
      }
    }

    if (!info.isLive) {
      return { status: "offline", detail: "This StripChat room is offline." };
    }
    if (info.status && info.status !== "public") {
      return {
        status: "private",
        detail: `This StripChat room is not public (status: ${info.status}).`,
      };
    }
    if (!info.modelId && !info.streamName) {
      return { status: "unavailable", detail: "StripChat did not expose a stream id for this room." };
    }

    return makeResolved(buildStripchatMasterUrl(info), room, {
      title: info.username || info.name || "",
      poster: info.poster,
    });
  }

  const FORM_HEADERS = {
    "Content-Type": "application/x-www-form-urlencoded",
    "X-Requested-With": "XMLHttpRequest",
  };

  async function resolveChaturbate(room) {
    const baseUrl = siteBaseUrl(room, "https://chaturbate.com");
    const data = await fetchJson(`${baseUrl}/get_edge_hls_url_ajax/`, {
      method: "POST",
      headers: {
        ...FORM_HEADERS,
        Accept: "application/json, text/javascript, */*; q=0.01",
        Referer: roomPageUrl(room, baseUrl),
      },
      body: `room_slug=${encodeURIComponent(room.name)}&bandwidth=high`,
    });
    if (data && data.success === false) {
      return { status: "error", detail: "Chaturbate did not return a stream for this room." };
    }
    const status = data && typeof data.room_status === "string" ? data.room_status : "";
    const url = data && typeof data.url === "string" ? data.url : "";
    if (status === "public" && isHttpUrl(url)) {
      return makeResolved(url, room);
    }
    if (status && status !== "public") {
      if (status === "private" || status === "group" || status === "hidden") {
        return { status: "private", detail: `Chaturbate reports this room is not public (${status}).` };
      }
      return { status: "offline", detail: `Chaturbate reports this room is not live (${status}).` };
    }
    return { status: "error", detail: "Chaturbate did not return a stream for this room." };
  }

  async function resolveBongaCams(room) {
    const baseUrl = siteBaseUrl(room, "https://bongacams.com");
    const data = await fetchJson(`${baseUrl}/tools/amf.php`, {
      method: "POST",
      headers: {
        ...FORM_HEADERS,
        Accept: "application/json, text/javascript, */*; q=0.01",
        Referer: roomPageUrl(room, baseUrl),
      },
      body: `method=getRoomData&args%5B%5D=${encodeURIComponent(room.name)}&args%5B%5D=false`,
    });
    if (!data || data.status === "error") {
      return { status: "error", detail: "BongaCams did not return room data for this room." };
    }

    let username = room.name;
    const performer = data.performerData && typeof data.performerData === "object" ? data.performerData : null;
    if (performer) {
      if (typeof performer.username === "string" && performer.username) {
        username = performer.username;
      }
      const showType = typeof performer.showType === "string" ? performer.showType : "";
      if (showType === "private" || showType === "group") {
        return { status: "private", detail: `BongaCams reports this room is in a ${showType} show.` };
      }
    }

    const local = data.localData && typeof data.localData === "object" ? data.localData : null;
    const server = normalizeServerUrl(local && typeof local.videoServerUrl === "string" ? local.videoServerUrl : "");
    if (!server) {
      return { status: "error", detail: "BongaCams did not include a stream server for this room." };
    }
    return makeResolved(`${server}/hls/stream_${username}/playlist.m3u8`, room, { title: username });
  }

  async function resolveCam4(room) {
    const baseUrl = siteBaseUrl(room, "https://www.cam4.com");
    const data = await fetchJson(
      `${baseUrl}/rest/v1.0/profile/${encodeURIComponent(room.name)}/streamInfo`,
      { headers: { Accept: "application/json", Referer: roomPageUrl(room, baseUrl) } },
    );
    const url = data && typeof data.cdnURL === "string" ? data.cdnURL : "";
    if (!isHttpUrl(url)) {
      return { status: "error", detail: "Cam4 did not return a stream URL for this room." };
    }
    return makeResolved(url, room);
  }

  async function resolveCamSoda(room) {
    const baseUrl = siteBaseUrl(room, "https://camsoda.com");
    const guest = `guest_${Math.floor(10000 + Math.random() * 90000)}`;
    const data = await fetchJson(
      `${baseUrl}/api/v1/video/vtoken/${encodeURIComponent(room.name)}?username=${guest}`,
      { headers: { Accept: "application/json", Referer: roomPageUrl(room, baseUrl) } },
    );
    const streamName = data && typeof data.stream_name === "string" ? data.stream_name : "";
    if (!streamName) {
      return { status: "error", detail: "CamSoda did not return a stream for this room." };
    }
    const token = data && typeof data.token === "string" ? data.token : "";
    const servers = data && Array.isArray(data.edge_servers) ? data.edge_servers : [];
    for (const raw of servers) {
      if (typeof raw !== "string" || !raw.trim()) {
        continue;
      }
      const server = normalizeServerUrl(raw);
      let url = `${server}/${streamName}_v1/index.ll.m3u8?filter=tracks:v4v3v2v1a1a2&multitrack=true`;
      if (token) {
        url += `&token=${token}`;
      }
      return makeResolved(url, room);
    }
    return { status: "error", detail: "CamSoda did not return an edge server for this room." };
  }

  async function resolveDreamcam(room) {
    const baseUrl = siteBaseUrl(room, "https://dreamcam.com");
    const data = await fetchJson(
      `https://bss.dreamcamtrue.com/api/clients/v1/broadcasts/models/${encodeURIComponent(room.name)}`,
      { headers: { Accept: "application/json", Referer: roomPageUrl(room, baseUrl) } },
    );
    const broadcastStatus = data && typeof data.broadcastStatus === "string" ? data.broadcastStatus : "";
    if (broadcastStatus && broadcastStatus !== "public") {
      if (broadcastStatus === "private" || broadcastStatus === "group") {
        return { status: "private", detail: `Dreamcam reports this room is not public (${broadcastStatus}).` };
      }
      return { status: "offline", detail: `Dreamcam reports this room is not live (${broadcastStatus}).` };
    }

    const streams = data && Array.isArray(data.streams) ? data.streams : [];
    const variants = [];
    for (const stream of streams) {
      if (!stream || typeof stream !== "object") {
        continue;
      }
      if (stream.streamType === "video2D" && stream.status === "online" && isHttpUrl(stream.url)) {
        variants.push({
          url: stream.url,
          width: toDimension(stream.width ?? stream.videoWidth),
          height: toDimension(stream.height ?? stream.videoHeight),
          bandwidth: Number(stream.bandwidth) || 0,
          name: typeof stream.name === "string" ? stream.name : "",
        });
      }
    }
    if (variants.length > 0) {
      return makeResolvedVariants(variants, room);
    }
    if (broadcastStatus === "public") {
      return { status: "offline", detail: "Dreamcam reports this room is online but has no public video stream." };
    }
    return { status: "error", detail: "Dreamcam did not return broadcast data for this room." };
  }

  async function resolveFlirt4Free(room) {
    const baseUrl = siteBaseUrl(room, "https://www.flirt4free.com");
    const page = await fetchText(`${baseUrl}/?model=${encodeURIComponent(room.name)}`, {
      headers: {
        Accept: "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        Referer: roomPageUrl(room, baseUrl),
      },
    });
    const arrayText = extractJsonAfterMarker(page, "window.__homePageData__", "[");
    let modelId = "";
    if (arrayText) {
      try {
        const models = JSON.parse(arrayText);
        if (Array.isArray(models)) {
          for (const model of models) {
            if (!model || typeof model !== "object") {
              continue;
            }
            if (toLower(model.model_seo_name) !== toLower(room.name)) {
              continue;
            }
            modelId = toId(model.model_id);
            break;
          }
        }
      } catch {
        modelId = "";
      }
    }
    if (!modelId) {
      return { status: "error", detail: "Flirt4Free did not list this model." };
    }

    const data = await fetchJson(
      `${baseUrl}/ws/chat/get-stream-urls.php?model_id=${encodeURIComponent(modelId)}`,
      { headers: { Accept: "application/json", Referer: roomPageUrl(room, baseUrl) } },
    );
    const code = data && Number.isFinite(Number(data.code)) ? Number(data.code) : -1;
    if (code !== 0 && code !== -1) {
      return { status: "unavailable", detail: "Flirt4Free did not return a stream for this room." };
    }
    const hls = data && data.data && Array.isArray(data.data.hls) ? data.data.hls : [];
    const variants = [];
    for (const entry of hls) {
      if (!entry || typeof entry.url !== "string") {
        continue;
      }
      let url = entry.url.trim();
      if (!url) {
        continue;
      }
      if (url.startsWith("//")) {
        url = "https:" + url;
      } else if (url.startsWith("/")) {
        url = baseUrl + url;
      }
      if (!isHttpUrl(url)) {
        continue;
      }
      const quality = typeof entry.quality === "string" ? entry.quality.trim() : "";
      let height = toDimension(entry.height ?? entry.videoHeight);
      if (!height && /^(\d{3,4})p$/i.test(quality)) {
        height = Number(quality.slice(0, -1));
      }
      variants.push({
        url,
        width: toDimension(entry.width ?? entry.videoWidth),
        height,
        bandwidth: Number(entry.bandwidth) || 0,
        name: quality || (typeof entry.name === "string" ? entry.name : ""),
      });
    }
    if (variants.length > 0) {
      return makeResolvedVariants(variants, room);
    }
    return { status: "unavailable", detail: "Flirt4Free did not return a playable HLS stream for this room." };
  }

  async function resolveStreamate(room) {
    const baseUrl = siteBaseUrl(room, "https://streamate.com");
    const data = await fetchJson(
      `https://manifest-server.naiadsystems.com/live/s:${encodeURIComponent(room.name)}.json?last=load&format=mp4-hls`,
      {
        headers: {
          "Content-Type": "application/json",
          Accept: "application/json",
          Referer: `${baseUrl}/`,
          Origin: baseUrl,
        },
      },
    );
    const formats = data && data.formats && typeof data.formats === "object" ? data.formats : null;
    const hls = formats && formats["mp4-hls"] && typeof formats["mp4-hls"] === "object" ? formats["mp4-hls"] : null;
    if (!hls || !Array.isArray(hls.encodings)) {
      return { status: "error", detail: "Streamate did not return stream data for this room." };
    }

    const variants = [];
    for (const encoding of hls.encodings) {
      if (!encoding || typeof encoding !== "object") {
        continue;
      }
      const location = typeof encoding.location === "string" ? encoding.location : "";
      if (!isHttpUrl(location)) {
        continue;
      }
      variants.push({
        url: location,
        width: toDimension(encoding.videoWidth),
        height: toDimension(encoding.videoHeight),
        bandwidth: Number(encoding.bandwidth) || 0,
      });
    }
    if (variants.length === 0) {
      return { status: "offline", detail: "Streamate did not return a live HLS stream for this room." };
    }
    // Streamate returns one HLS location per encoding instead of a master
    // playlist, so expose each distinct resolution as its own stream.
    return makeResolvedVariants(variants, room);
  }

  async function resolveXLoveCam(room) {
    const baseUrl = siteBaseUrl(room, "https://www.xlovecam.com");
    const headers = {
      ...FORM_HEADERS,
      Accept: "application/json, text/javascript, */*; q=0.01",
      Referer: roomPageUrl(room, baseUrl),
    };
    for (const locale of ["hu", "en"]) {
      let listData;
      try {
        listData = await fetchJson(`${baseUrl}/${locale}/performerAction/onlineList`, {
          method: "POST",
          headers,
          body:
            `config%5Bnickname%5D=${encodeURIComponent(room.name)}` +
            "&config%5Bfavorite%5D=0&config%5Brecent%5D=0&config%5Bvip%5D=0" +
            "&config%5Bsort%5D%5Bid%5D=35&offset%5Bfrom%5D=0&offset%5Blength%5D=35" +
            "&origin=filter-chg&stat=0",
        });
      } catch {
        continue;
      }

      const content = listData && listData.content && typeof listData.content === "object" ? listData.content : null;
      const performers = content && Array.isArray(content.performerList) ? content.performerList : [];
      let performerId = "";
      for (const performer of performers) {
        if (!performer || typeof performer !== "object") {
          continue;
        }
        if (toLower(performer.nickname) !== toLower(room.name)) {
          continue;
        }
        performerId = toId(performer.id);
        break;
      }
      if (!performerId) {
        continue;
      }

      let roomData;
      try {
        roomData = await fetchJson(`${baseUrl}/${locale}/performerAction/getPerformerRoom`, {
          method: "POST",
          headers,
          body: `performerId=${encodeURIComponent(performerId)}`,
        });
      } catch {
        continue;
      }
      const roomContent = roomData && roomData.content && typeof roomData.content === "object" ? roomData.content : null;
      const performer =
        roomContent && roomContent.performer && typeof roomContent.performer === "object"
          ? roomContent.performer
          : null;
      if (!performer) {
        continue;
      }
      if (performer.enabled === false) {
        return { status: "offline", detail: "XloveCam reports this performer is disabled." };
      }
      if (Number(performer.online) !== 1) {
        return { status: "offline", detail: "XloveCam reports this performer is offline." };
      }
      const url = typeof performer.hlsPlaylistFree === "string" ? performer.hlsPlaylistFree : "";
      if (isHttpUrl(url)) {
        return makeResolved(url, room);
      }
      return { status: "unavailable", detail: "XloveCam did not return a free HLS playlist for this performer." };
    }
    return { status: "error", detail: "XloveCam did not return a performer listing." };
  }

  function connectTextWebSocket(url, timeoutMs) {
    return new Promise((resolve, reject) => {
      if (typeof WebSocket !== "function") {
        reject(new Error("WebSocket is unavailable."));
        return;
      }

      let socket;
      try {
        socket = new WebSocket(url);
      } catch (error) {
        reject(error);
        return;
      }
      socket.binaryType = "arraybuffer";

      const messages = [];
      let notify = null;
      let closed = false;
      let opened = false;
      let timer = setTimeout(() => {
        if (!opened) {
          try {
            socket.close();
          } catch {
            // Ignore close failures.
          }
          reject(new Error("WebSocket connection timed out."));
        }
      }, timeoutMs);

      const push = (text) => {
        if (notify) {
          const wake = notify;
          notify = null;
          wake(text);
        } else {
          messages.push(text);
        }
      };

      socket.onopen = () => {
        opened = true;
        clearTimeout(timer);
        resolve({
          send(text) {
            socket.send(text);
          },
          nextMessage(waitMs) {
            return new Promise((res) => {
              if (messages.length > 0) {
                res(messages.shift());
                return;
              }
              if (closed) {
                res(null);
                return;
              }
              let done = false;
              let wake = null;
              const messageTimer = setTimeout(() => {
                if (notify === wake) {
                  notify = null;
                }
                if (!done) {
                  done = true;
                  res(null);
                }
              }, waitMs);
              wake = (value) => {
                if (done) {
                  return;
                }
                done = true;
                clearTimeout(messageTimer);
                res(value);
              };
              notify = wake;
            });
          },
          close() {
            closed = true;
            try {
              socket.close();
            } catch {
              // Ignore close failures.
            }
          },
        });
      };

      socket.onmessage = (event) => {
        const data = event.data;
        if (typeof data === "string") {
          push(data);
        } else if (typeof ArrayBuffer !== "undefined" && data instanceof ArrayBuffer) {
          push(new TextDecoder().decode(data));
        } else if (data && typeof data.text === "function") {
          data.text().then(push).catch(() => {});
        }
      };

      socket.onerror = () => {
        if (!opened) {
          clearTimeout(timer);
          reject(new Error("WebSocket connection failed."));
        }
      };

      socket.onclose = () => {
        closed = true;
        if (!opened) {
          clearTimeout(timer);
          reject(new Error("WebSocket closed before connecting."));
        }
        if (notify) {
          const wake = notify;
          notify = null;
          wake(null);
        }
      };
    });
  }

  async function resolveMyFreeCams(room) {
    const baseUrl = siteBaseUrl(room, "https://www.myfreecams.com");
    const config = await fetchJson(`${baseUrl}/_js/serverconfig.js`, {
      headers: { Accept: "application/javascript, application/json, */*" },
    });
    const chatServers =
      config && Array.isArray(config.chat_servers)
        ? config.chat_servers.filter((server) => typeof server === "string" && server)
        : [];
    if (chatServers.length === 0) {
      return { status: "error", detail: "MyFreeCams did not return chat servers." };
    }

    const servers = [...chatServers];
    for (let index = servers.length - 1; index > 0; index -= 1) {
      const swap = Math.floor(Math.random() * (index + 1));
      [servers[index], servers[swap]] = [servers[swap], servers[index]];
    }

    let connection = null;
    for (let index = 0; index < servers.length && index < 8; index += 1) {
      try {
        connection = await connectTextWebSocket(`wss://${servers[index]}.myfreecams.com/fcsl`, WS_TIMEOUT_MS);
        break;
      } catch {
        connection = null;
      }
    }
    if (!connection) {
      return { status: "error", detail: "Could not connect to MyFreeCams." };
    }

    try {
      connection.send("hello fcserver\n\0");
      const hex = "0123456789abcdef";
      let token = "";
      for (let index = 0; index < 32; index += 1) {
        token += hex[Math.floor(Math.random() * 16)];
      }
      connection.send(`1 0 0 20071025 0 ${token}@guest:guest\n`);

      let buffer = "";
      let payload = "";
      for (let iteration = 0; iteration < 80 && !payload; iteration += 1) {
        const chunk = await connection.nextMessage(8000);
        if (chunk === null || chunk === undefined) {
          break;
        }
        buffer += chunk;
        while (true) {
          const space = buffer.indexOf(" ");
          if (space < 0 || space < 7) {
            break;
          }
          const header = buffer.slice(0, space);
          const length = Number.parseInt(header.slice(0, 6), 10);
          const type = Number.parseInt(header.slice(6), 10);
          if (!Number.isFinite(length) || !Number.isFinite(type)) {
            buffer = buffer.slice(space + 1);
            continue;
          }
          if (length <= 0 || buffer.length < 6 + length) {
            break;
          }
          const message = buffer.slice(6, 6 + length);
          buffer = buffer.slice(6 + length);
          if (type === 1) {
            connection.send(`10 0 0 20 0 ${room.name}\n`);
          } else if (type === 10) {
            payload = message;
            break;
          }
        }
      }

      if (!payload) {
        return { status: "error", detail: "MyFreeCams did not return room data." };
      }

      let jsonText;
      try {
        jsonText = decodeURIComponent(payload);
      } catch {
        jsonText = payload;
      }
      const open = jsonText.indexOf("{");
      if (open < 0) {
        return { status: "error", detail: "MyFreeCams returned an unexpected response." };
      }
      const data = JSON.parse(jsonText.slice(open));
      const status = Math.trunc(Number(data.vs ?? -1));
      if (status !== 0 && status !== 90) {
        return { status: "offline", detail: "MyFreeCams reports this room is offline or not public." };
      }
      const uid = Math.trunc(Number(data.uid ?? 0));
      const user = data.u && typeof data.u === "object" ? data.u : null;
      if (uid <= 0 || !user) {
        return { status: "error", detail: "MyFreeCams did not return a model id." };
      }
      const camserv = Math.trunc(Number(user.camserv ?? 0));
      if (camserv <= 0) {
        return { status: "offline", detail: "MyFreeCams reports this model is offline." };
      }

      const key = String(camserv);
      let server = "";
      let isWzobs = false;
      for (const section of ["h5video_servers", "wzobs_servers"]) {
        const group = config[section] && typeof config[section] === "object" ? config[section] : null;
        if (!group || typeof group[key] !== "string") {
          continue;
        }
        server = group[key];
        isWzobs = section === "wzobs_servers";
        break;
      }
      if (!server) {
        return { status: "error", detail: "MyFreeCams did not return a video server." };
      }

      const videoId = 100000000 + uid;
      const prefix = isWzobs ? "mfc_a_" : "mfc_";
      return makeResolved(
        `https://${server}.myfreecams.com/NxServer/ngrp:${prefix}${videoId}.f4v_mobile/playlist.m3u8`,
        room,
      );
    } finally {
      connection.close();
    }
  }

  async function resolveFC2Live(room) {
    const baseUrl = siteBaseUrl(room, "https://live.fc2.com");
    const pageUrl = roomPageUrl(room, baseUrl);
    const ajaxHeaders = {
      ...FORM_HEADERS,
      Accept: "application/json, text/javascript, */*; q=0.01",
      Referer: pageUrl,
    };

    const member = await fetchJson(`${baseUrl}/api/memberApi.php`, {
      method: "POST",
      headers: ajaxHeaders,
      body: `channel=1&profile=1&user=1&streamid=${encodeURIComponent(room.name)}`,
    });
    const channel =
      member && member.data && member.data.channel_data && typeof member.data.channel_data === "object"
        ? member.data.channel_data
        : null;
    const version = channel && typeof channel.version === "string" ? channel.version : "";
    if (!version) {
      return { status: "error", detail: "FC2Live did not return channel data for this room." };
    }

    const control = await fetchJson(`${baseUrl}/api/getControlServer.php`, {
      method: "POST",
      headers: ajaxHeaders,
      body:
        `channel_id=${encodeURIComponent(room.name)}` +
        `&mode=play&orz=&channel_version=${encodeURIComponent(version)}` +
        "&client_version=2.1.0%0A%20%5B1%5D&client_type=pc&client_app=browser_hls&ipv6=",
    });
    const controlToken = control && typeof control.control_token === "string" ? control.control_token : "";
    const socketUrl = control && typeof control.url === "string" ? control.url : "";
    if (!controlToken || !socketUrl) {
      return { status: "error", detail: "FC2Live did not return control server details." };
    }

    let connection;
    try {
      connection = await connectTextWebSocket(
        `${socketUrl}?control_token=${encodeURIComponent(controlToken)}`,
        WS_TIMEOUT_MS,
      );
    } catch {
      return { status: "error", detail: "Could not connect to FC2Live." };
    }

    try {
      let ready = false;
      for (let index = 0; index < 30; index += 1) {
        const message = await connection.nextMessage(8000);
        if (message === null || message === undefined) {
          break;
        }
        if (message.includes("connect_complete")) {
          ready = true;
          break;
        }
      }
      if (!ready) {
        return { status: "error", detail: "FC2Live did not complete the connection." };
      }

      connection.send(JSON.stringify({ name: "get_hls_information", arguments: {}, id: 1 }));
      let response = "";
      for (let index = 0; index < 40; index += 1) {
        const message = await connection.nextMessage(8000);
        if (message === null || message === undefined) {
          break;
        }
        if (message.includes('"name":"_response_"')) {
          response = message;
          break;
        }
      }
      if (!response) {
        return { status: "error", detail: "FC2Live did not return playback information." };
      }

      const json = JSON.parse(response);
      const playlists =
        json && json.arguments && Array.isArray(json.arguments.playlists) ? json.arguments.playlists : [];
      let masterUrl = "";
      const variants = [];
      for (const entry of playlists) {
        if (!entry || typeof entry !== "object") {
          continue;
        }
        const url = typeof entry.url === "string" ? entry.url : "";
        if (!isHttpUrl(url)) {
          continue;
        }
        if (url.includes("master_playlist")) {
          masterUrl = url;
          break;
        }
        const quality = typeof entry.quality === "string" ? entry.quality.trim() : "";
        let height = toDimension(entry.height ?? entry.videoHeight);
        if (!height && /^(\d{3,4})p$/i.test(quality)) {
          height = Number(quality.slice(0, -1));
        }
        variants.push({
          url,
          width: toDimension(entry.width ?? entry.videoWidth),
          height,
          bandwidth: Number(entry.bandwidth) || 0,
          name: quality || (typeof entry.name === "string" ? entry.name : ""),
        });
      }
      if (masterUrl) {
        // The standard master lists every available resolution; the generic
        // master-playlist expansion turns it into one stream per resolution.
        return makeResolved(masterUrl, room);
      }
      if (variants.length > 0) {
        return makeResolvedVariants(variants, room);
      }
      return { status: "offline", detail: "FC2Live did not return a HLS playlist for this room." };
    } finally {
      connection.close();
    }
  }

  const RESOLVERS = {
    stripchat: resolveStripchat,
    chaturbate: resolveChaturbate,
    bongacams: resolveBongaCams,
    cam4: resolveCam4,
    camsoda: resolveCamSoda,
    dreamcam: resolveDreamcam,
    flirt4free: resolveFlirt4Free,
    streamate: resolveStreamate,
    xlovecam: resolveXLoveCam,
    myfreecams: resolveMyFreeCams,
    fc2live: resolveFC2Live,
  };

  async function resolveRoomStream(room, context) {
    if (!room || !RESOLVERS[room.siteId]) {
      return { status: "not-found" };
    }
    try {
      return (await RESOLVERS[room.siteId](room, context || {})) || { status: "not-found" };
    } catch (error) {
      return {
        status: "error",
        detail: error && error.message ? error.message : "Could not reach the site.",
      };
    }
  }

  globalThis.SideHosSites = {
    SITE_DEFINITIONS,
    findSiteByHost,
    extractRoomNameFromUrl,
    parseRoomPage,
    extractJsonAfterMarker,
    interpretStripchatState,
    extractStripchatStateFromHtml,
    buildStripchatMasterUrl,
    canonicalizeStripchatHlsUrl,
    resolveStripchatList,
    resolveRoomStream,
    // Exported for regression tests.
    _resolvers: RESOLVERS,
  };
})();
