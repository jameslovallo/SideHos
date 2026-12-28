/*
 * SideHos background event page.
 *
 * Watches media-related network responses per tab and remembers useful
 * candidates (HLS/DASH playlists and direct video files) together with the
 * headers the page used (Referer, Origin, Authorization, custom X-* headers).
 * HLS media segments are ignored here so live streams resolve to their
 * playlists instead of a stream of short segment files. The popup merges
 * these with DOM/performance/page-source data, probes playlists, and asks
 * the cookies API for the current cookie jar before posting to SideHos.
 */

"use strict";

const TAB_KEY_PREFIX = "tab:";
const MAX_CANDIDATES_PER_TAB = 80;
const MAX_PENDING_REQUESTS = 600;
const MAX_EXTRA_HEADERS = 16;
const MAX_HEADER_VALUE_LENGTH = 4096;

const HLS_CONTENT_TYPES = new Set([
  "application/vnd.apple.mpegurl",
  "application/x-mpegurl",
  "application/mpegurl",
  "audio/mpegurl",
  "audio/x-mpegurl",
  "vnd.apple.mpegurl",
]);

const HLS_EXTENSIONS = new Set([".m3u8", ".m3u"]);

const BG_DIRECT_EXTENSIONS = new Set([
  ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ogv", ".3gp",
  ".mpg", ".mpeg",
]);

const SEGMENT_EXTENSIONS = new Set([
  ".ts", ".m4s", ".m4a", ".m4v_", ".m4f", ".aac", ".vtt", ".srt", ".key",
  ".cmfv", ".cmfa", ".init", ".part", ".tmp", ".jpg", ".jpeg", ".png", ".webp",
  ".gif", ".svg", ".js", ".css", ".map", ".woff", ".woff2",
]);

const BG_SEGMENT_CONTENT_TYPES = new Set([
  "video/mp2t",
  "video/iso.segment",
  "audio/iso.segment",
  "video/vnd.dlna.mpeg-tts",
  "application/octet-stream;segment",
]);

const BLOCKED_CONTENT_TYPE_PREFIXES = [
  "text/html", "application/xhtml", "text/css", "application/javascript",
  "text/javascript", "application/json", "image/", "font/", "audio/",
  "text/vtt", "application/vnd.ms-fontobject",
];

const BLOCKED_CONTENT_TYPES = new Set([
  "text/plain", "application/xml", "text/xml", "application/x-javascript",
  "application/ecmascript", "text/ecmascript", "application/pdf",
]);

const SEGMENT_NAME_PATTERN =
  /^(?:init|seg|segment|chunk|fragment|frag|part|slice|piece|fileSequence)[-_]?\d*(?:[-_](?:stream|video|audio)\d+)?(?:[-_]\d+)?\.(mp4|m4v|m4s|ts)$/i;

// Health-check playlists (StripChat's edge-hls.../ping.m3u8, for example)
// answer #EXTM3U but are not a playable stream.
const NOISE_PLAYLIST_NAME_PATTERN = /^(?:ping|health(?:check)?)\.m3u8$/i;

const CAPTURED_REQUEST_HEADERS = new Set([
  "referer", "origin", "user-agent", "authorization", "cookie",
]);

// Headers that must never be replayed upstream (same list as the app validator,
// plus hop-by-hop headers that are meaningless for a new connection).
const FORBIDDEN_EXTRA_HEADERS = new Set([
  "host", "content-length", "transfer-encoding", "connection", "keep-alive",
  "proxy-connection", "upgrade", "te", "trailer", "range", "if-range",
  "accept-encoding", "cache-control", "pragma", "priority", "dnt",
  "upgrade-insecure-requests", "sec-fetch-dest", "sec-fetch-mode",
  "sec-fetch-site", "sec-fetch-user", "sec-ch-ua", "sec-ch-ua-mobile",
  "sec-ch-ua-platform", "x-moz", "cookie", "authorization",
]);

const WATCHED_TYPES = ["main_frame", "media", "xmlhttprequest", "object", "other"];

/** @type {Map<number, {pageUrl: string, candidates: Array<object>}>} */
const tabStates = new Map();

/** @type {Map<string, {tabId: number, url: string, method: string, headers: object}>} */
const pendingRequests = new Map();

let loaded = false;
let loadPromise = null;

function normalizePageUrl(url) {
  if (!url) {
    return "";
  }
  try {
    const parsed = new URL(url);
    parsed.hash = "";
    return parsed.href;
  } catch {
    return url;
  }
}

function samePageUrl(left, right) {
  const a = normalizePageUrl(left);
  const b = normalizePageUrl(right);
  if (!a || !b) {
    return false;
  }
  if (a === b) {
    return true;
  }
  try {
    const pa = new URL(a);
    const pb = new URL(b);
    const pathA = pa.pathname.replace(/\/+$/, "") || "/";
    const pathB = pb.pathname.replace(/\/+$/, "") || "/";
    return pa.protocol === pb.protocol &&
      pa.host.toLowerCase() === pb.host.toLowerCase() &&
      pathA === pathB &&
      pa.search === pb.search;
  } catch {
    return false;
  }
}

function stripHash(url) {
  if (!url) {
    return "";
  }
  try {
    const parsed = new URL(url);
    parsed.hash = "";
    return parsed.href;
  } catch {
    return url;
  }
}

function safeStorageSession() {
  try {
    return browser.storage && browser.storage.session ? browser.storage.session : null;
  } catch {
    return null;
  }
}

async function ensureLoaded() {
  if (loaded) {
    return;
  }
  if (!loadPromise) {
    loadPromise = (async () => {
      const session = safeStorageSession();
      if (session) {
        try {
          const stored = await session.get(null);
          for (const [key, value] of Object.entries(stored || {})) {
            if (!key.startsWith(TAB_KEY_PREFIX) || !value || !Array.isArray(value.candidates)) {
              continue;
            }
            const tabId = Number(key.slice(TAB_KEY_PREFIX.length));
            if (!Number.isInteger(tabId) || tabStates.has(tabId)) {
              continue;
            }
            tabStates.set(tabId, {
              pageUrl: typeof value.pageUrl === "string" ? value.pageUrl : "",
              candidates: value.candidates.filter(isUsableCandidate).slice(0, MAX_CANDIDATES_PER_TAB),
            });
          }
        } catch {
          // storage.session is a cache only; carry on with in-memory state.
        }
      }
      loaded = true;
    })();
  }
  await loadPromise;
}

function isUsableCandidate(candidate) {
  return Boolean(
    candidate &&
    typeof candidate.url === "string" &&
    ["hls", "dash", "file"].includes(candidate.kind),
  );
}

function persistTab(tabId) {
  const session = safeStorageSession();
  if (!session) {
    return;
  }
  const state = tabStates.get(tabId);
  try {
    if (state) {
      const promise = session.set({
        [TAB_KEY_PREFIX + tabId]: {
          pageUrl: state.pageUrl,
          candidates: state.candidates,
        },
      });
      if (promise && typeof promise.catch === "function") {
        promise.catch(() => {});
      }
    } else {
      const promise = session.remove(TAB_KEY_PREFIX + tabId);
      if (promise && typeof promise.catch === "function") {
        promise.catch(() => {});
      }
    }
  } catch {
    // Ignore storage failures.
  }
}

function getTabState(tabId, create = false, pageUrl = "") {
  let state = tabStates.get(tabId);
  if (!state && create) {
    state = { pageUrl: normalizePageUrl(pageUrl), candidates: [] };
    tabStates.set(tabId, state);
  }
  return state;
}

function clearTab(tabId, pageUrl = "") {
  if (tabId == null || tabId < 0) {
    return;
  }
  tabStates.set(tabId, { pageUrl: normalizePageUrl(pageUrl), candidates: [] });
  pendingRequests.forEach((pending, requestId) => {
    if (pending.tabId === tabId) {
      pendingRequests.delete(requestId);
    }
  });
  persistTab(tabId);
}

function removeTab(tabId) {
  tabStates.delete(tabId);
  pendingRequests.forEach((pending, requestId) => {
    if (pending.tabId === tabId) {
      pendingRequests.delete(requestId);
    }
  });
  persistTab(tabId);
}

function extensionOf(url) {
  try {
    const path = new URL(url).pathname;
    const name = path.slice(path.lastIndexOf("/") + 1).toLowerCase();
    const dot = name.lastIndexOf(".");
    return dot >= 0 ? name.slice(dot) : "";
  } catch {
    return "";
  }
}

function fileNameOf(url) {
  try {
    const path = new URL(url).pathname;
    const raw = path.slice(path.lastIndexOf("/") + 1);
    try {
      return decodeURIComponent(raw);
    } catch {
      return raw;
    }
  } catch {
    return "";
  }
}

function normalizeContentType(value) {
  if (!value) {
    return "";
  }
  return String(value).split(";")[0].trim().toLowerCase();
}

/**
 * Classifies a URL/content-type pair. Returns "hls", "dash", "file" or null
 * when the resource is a segment, an ordinary web asset, or unknown.
 */
function classifyCandidate(url, contentType) {
  let parsed;
  try {
    parsed = new URL(url);
  } catch {
    return null;
  }
  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
    return null;
  }

  const ct = normalizeContentType(contentType);
  const ext = extensionOf(url);

  if (HLS_CONTENT_TYPES.has(ct) || (HLS_EXTENSIONS.has(ext) && !BLOCKED_CONTENT_TYPE_PREFIXES.some((p) => ct.startsWith(p)))) {
    const name = fileNameOf(url);
    if (SEGMENT_NAME_PATTERN.test(name) || NOISE_PLAYLIST_NAME_PATTERN.test(name)) {
      return null;
    }
    return "hls";
  }

  if (ct === "application/dash+xml" || (ext === ".mpd" && !ct.startsWith("text/html"))) {
    return "dash";
  }

  if (BG_SEGMENT_CONTENT_TYPES.has(ct) || SEGMENT_EXTENSIONS.has(ext)) {
    return null;
  }

  if (BLOCKED_CONTENT_TYPE_PREFIXES.some((prefix) => ct.startsWith(prefix)) || BLOCKED_CONTENT_TYPES.has(ct)) {
    return null;
  }

  if (SEGMENT_NAME_PATTERN.test(fileNameOf(url))) {
    return null;
  }

  if (ct.startsWith("video/")) {
    return "file";
  }

  if (BG_DIRECT_EXTENSIONS.has(ext)) {
    const generic = !ct || ct === "application/octet-stream" || ct === "binary/octet-stream" || ct === "application/binary";
    if (generic || ct === "application/mp4") {
      return "file";
    }
  }

  return null;
}

function sanitizeHeaderValue(value) {
  if (typeof value !== "string") {
    return "";
  }
  const cleaned = value.replace(/[\r\n\0]+/g, " ").trim();
  if (!cleaned) {
    return "";
  }
  return cleaned.length > MAX_HEADER_VALUE_LENGTH ? cleaned.slice(0, MAX_HEADER_VALUE_LENGTH) : cleaned;
}

function extractRequestInfo(requestHeaders) {
  const info = {
    referer: "",
    origin: "",
    userAgent: "",
    authorization: "",
    cookie: "",
    headers: {},
  };
  let extraCount = 0;

  for (const header of requestHeaders || []) {
    if (!header || typeof header.name !== "string") {
      continue;
    }
    const lower = header.name.toLowerCase();
    const value = sanitizeHeaderValue(header.value);
    if (!value) {
      continue;
    }

    if (CAPTURED_REQUEST_HEADERS.has(lower)) {
      if (lower === "referer") {
        info.referer = value;
      } else if (lower === "origin") {
        info.origin = value;
      } else if (lower === "user-agent") {
        info.userAgent = value;
      } else if (lower === "authorization") {
        info.authorization = value;
      } else if (lower === "cookie") {
        info.cookie = value;
      }
      continue;
    }

    if (lower.startsWith("x-") && !FORBIDDEN_EXTRA_HEADERS.has(lower) && extraCount < MAX_EXTRA_HEADERS) {
      info.headers[header.name] = value;
      extraCount += 1;
    }
  }

  return info;
}

function onBeforeRequest(details) {
  if (details.type !== "main_frame" || details.tabId == null || details.tabId < 0) {
    return;
  }
  void (async () => {
    await ensureLoaded();
    clearTab(details.tabId, details.url);
  })();
}

async function onTabUpdated(tabId, changeInfo) {
  if (!Number.isInteger(tabId) || !changeInfo || typeof changeInfo.url !== "string") {
    return;
  }
  if (!/^https?:/i.test(changeInfo.url)) {
    return;
  }
  await ensureLoaded();
  const normalized = normalizePageUrl(changeInfo.url);
  const state = tabStates.get(tabId);
  if (!state) {
    tabStates.set(tabId, { pageUrl: normalized, candidates: [] });
    return;
  }
  if (!state.pageUrl) {
    state.pageUrl = normalized;
    persistTab(tabId);
    return;
  }
  if (!samePageUrl(state.pageUrl, normalized)) {
    // Single-page-app route change without a full navigation: drop the old
    // page's candidates so only traffic captured for the new page survives.
    clearTab(tabId, normalized);
  }
}

function onBeforeSendHeaders(details) {
  if (details.tabId == null || details.tabId < 0) {
    return;
  }
  if (details.method && details.method.toUpperCase() !== "GET") {
    return;
  }
  if (!/^https?:/i.test(details.url || "")) {
    return;
  }

  if (pendingRequests.size >= MAX_PENDING_REQUESTS) {
    const oldestKey = pendingRequests.keys().next().value;
    if (oldestKey !== undefined) {
      pendingRequests.delete(oldestKey);
    }
  }

  const headers = extractRequestInfo(details.requestHeaders);

  pendingRequests.set(details.requestId, {
    tabId: details.tabId,
    url: details.url,
    method: "GET",
    headers,
  });

  // Keep the event page alive until the response arrives, but avoid unbounded
  // growth if a response never completes.
  setTimeout(() => {
    pendingRequests.delete(details.requestId);
  }, 120000);
}

function parseContentLength(value) {
  if (!value) {
    return null;
  }
  const parsed = Number.parseInt(String(value).split(",")[0].trim(), 10);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : null;
}

function directoryOf(url) {
  try {
    const parsed = new URL(url);
    const path = parsed.pathname;
    const index = path.lastIndexOf("/");
    return parsed.origin + path.slice(0, index + 1);
  } catch {
    return "";
  }
}

/**
 * Drops HLS playlists that live in subdirectories of another captured HLS
 * playlist (variant/rendition playlists referenced by a master playlist).
 */
function pruneCapturedHlsVariants(candidates) {
  const hls = candidates.filter((candidate) => candidate.kind === "hls");
  if (hls.length < 2) {
    return candidates;
  }

  const removed = new Set();
  for (const ancestor of hls) {
    const ancestorDir = directoryOf(ancestor.url);
    if (!ancestorDir) {
      continue;
    }
    for (const descendant of hls) {
      if (descendant === ancestor) {
        continue;
      }
      const descendantDir = directoryOf(descendant.url);
      if (descendantDir && descendantDir !== ancestorDir && descendantDir.startsWith(ancestorDir)) {
        removed.add(descendant.url);
      }
    }
  }

  if (removed.size === 0) {
    return candidates;
  }
  // Never remove every entry: if the ancestor was itself removed by a higher
  // ancestor, the top-most ancestor remains and represents the stream.
  return candidates.filter((candidate) => candidate.kind !== "hls" || !removed.has(candidate.url));
}

function addCandidate(tabId, candidate) {
  const state = getTabState(tabId, true);
  const url = stripHash(candidate.url);

  if (candidate.kind === "hls") {
    const candidateDir = directoryOf(url);
    const existingAncestor = state.candidates.find((existing) =>
      existing.kind === "hls" &&
      existing.url !== url &&
      candidateDir &&
      directoryOf(existing.url) !== candidateDir &&
      candidateDir.startsWith(directoryOf(existing.url)));
    if (existingAncestor) {
      return;
    }
  }

  const existing = state.candidates.find((item) => item.url === url);
  if (existing) {
    // Merge richer data into the existing entry.
    for (const field of ["contentType", "sizeBytes", "resourceType", "httpStatus", "referer", "origin", "userAgent", "authorization", "cookie"]) {
      if (existing[field] == null || existing[field] === "" || existing[field] === 0) {
        if (candidate[field] != null && candidate[field] !== "" && candidate[field] !== 0) {
          existing[field] = candidate[field];
        }
      }
    }
    if (candidate.headers && Object.keys(candidate.headers).length > 0) {
      existing.headers = { ...(existing.headers || {}), ...candidate.headers };
    }
    if (candidate.kind === "hls" || candidate.kind === "dash") {
      if (existing.kind === "file") {
        existing.kind = candidate.kind;
      }
    }
    existing.lastSeen = Date.now();
    persistTab(tabId);
    return;
  }

  if (state.candidates.length >= MAX_CANDIDATES_PER_TAB) {
    const replaceIndex = state.candidates.findIndex((item) => item.kind === "file");
    if (replaceIndex < 0 || candidate.kind === "file") {
      return;
    }
    state.candidates.splice(replaceIndex, 1);
  }

  state.candidates.push({
    url,
    kind: candidate.kind,
    contentType: candidate.contentType || "",
    sizeBytes: candidate.sizeBytes || null,
    resourceType: candidate.resourceType || "",
    httpStatus: candidate.httpStatus || null,
    from: "network",
    referer: candidate.referer || "",
    origin: candidate.origin || "",
    userAgent: candidate.userAgent || "",
    authorization: candidate.authorization || "",
    cookie: candidate.cookie || "",
    headers: candidate.headers || {},
    discoveredAt: Date.now(),
    lastSeen: Date.now(),
  });

  // If this new playlist is a parent of previously captured playlists, remove
  // the children that are now redundant.
  if (candidate.kind === "hls") {
    const newDir = directoryOf(url);
    state.candidates = state.candidates.filter((item) => {
      if (item === state.candidates[state.candidates.length - 1] || item.kind !== "hls" || item.url === url) {
        return true;
      }
      const dir = directoryOf(item.url);
      return !(newDir && dir && dir !== newDir && dir.startsWith(newDir));
    });
  }

  persistTab(tabId);
}

function onHeadersReceived(details) {
  if (details.tabId == null || details.tabId < 0) {
    return;
  }
  if (!/^https?:/i.test(details.url || "")) {
    return;
  }

  const pending = pendingRequests.get(details.requestId);
  const status = typeof details.statusCode === "number" ? details.statusCode : 200;
  const responseHeaders = details.responseHeaders || [];

  const contentTypeHeader = responseHeaders.find((header) => header.name.toLowerCase() === "content-type");
  const contentLengthHeader = responseHeaders.find((header) => header.name.toLowerCase() === "content-length");
  const contentType = contentTypeHeader ? contentTypeHeader.value : "";
  const kind = classifyCandidate(details.url, contentType);

  if (status >= 200 && status < 300 && kind) {
    const headerInfo = pending ? pending.headers : extractRequestInfo([]);
    addCandidate(details.tabId, {
      url: details.url,
      kind,
      contentType: normalizeContentType(contentType),
      sizeBytes: status === 200 ? parseContentLength(contentLengthHeader && contentLengthHeader.value) : null,
      // details.type tells us how the page loaded it ("media" = a real
      // <video>/<audio> load, "xmlhttprequest"/"other" = script fetch, which
      // is how MSE players pull HLS/DASH segments).
      resourceType: typeof details.type === "string" ? details.type : "",
      httpStatus: status,
      referer: headerInfo.referer,
      origin: headerInfo.origin,
      userAgent: headerInfo.userAgent,
      authorization: headerInfo.authorization,
      cookie: headerInfo.cookie,
      headers: headerInfo.headers,
    });
  }

  pendingRequests.delete(details.requestId);
}

function onRequestFinished(details) {
  pendingRequests.delete(details.requestId);
}

async function getCandidatesForTab(tabId, currentPageUrl) {
  await ensureLoaded();
  if (!Number.isInteger(tabId)) {
    return { candidates: [], pageUrl: "" };
  }

  let state = tabStates.get(tabId);
  const normalizedCurrent = normalizePageUrl(currentPageUrl || "");
  if (state && normalizedCurrent && state.pageUrl && !samePageUrl(state.pageUrl, normalizedCurrent)) {
    // Fallback for a single-page-app route change if tabs.onUpdated has not
    // already reset the tab (for example if the popup opened mid-navigation).
    clearTab(tabId, normalizedCurrent);
    state = tabStates.get(tabId);
  } else if (state && normalizedCurrent && !state.pageUrl) {
    state.pageUrl = normalizedCurrent;
    persistTab(tabId);
  }

  if (!state) {
    state = getTabState(tabId, true, normalizedCurrent);
  }

  const candidates = pruneCapturedHlsVariants(state.candidates.map((candidate) => ({ ...candidate })));
  state.candidates = candidates;
  return { candidates, pageUrl: state.pageUrl || normalizedCurrent };
}

browser.runtime.onMessage.addListener((message) => {
  if (!message || typeof message !== "object") {
    return undefined;
  }
  if (message.type === "sidehos:getCandidates") {
    return getCandidatesForTab(message.tabId, message.pageUrl);
  }
  if (message.type === "sidehos:clearCandidates") {
    return (async () => {
      await ensureLoaded();
      if (Number.isInteger(message.tabId)) {
        clearTab(message.tabId);
      }
      return { ok: true };
    })();
  }
  return undefined;
});

browser.webRequest.onBeforeRequest.addListener(onBeforeRequest, {
  urls: ["<all_urls>"],
  types: ["main_frame"],
});

browser.webRequest.onBeforeSendHeaders.addListener(
  onBeforeSendHeaders,
  { urls: ["<all_urls>"], types: WATCHED_TYPES },
  ["requestHeaders"],
);

browser.webRequest.onHeadersReceived.addListener(
  onHeadersReceived,
  { urls: ["<all_urls>"], types: WATCHED_TYPES },
  ["responseHeaders"],
);

browser.webRequest.onCompleted.addListener(
  onRequestFinished,
  { urls: ["<all_urls>"], types: WATCHED_TYPES },
);

browser.webRequest.onErrorOccurred.addListener(
  onRequestFinished,
  { urls: ["<all_urls>"], types: WATCHED_TYPES },
);

browser.tabs.onUpdated.addListener((tabId, changeInfo) => {
  void onTabUpdated(tabId, changeInfo);
});

browser.tabs.onRemoved.addListener((tabId) => {
  void (async () => {
    await ensureLoaded();
    removeTab(tabId);
  })();
});

// Pick up tabs that are already open when the event page restarts.
void ensureLoaded();

/* ---------- Context menu: send a link or tab to SideHos ---------- */

const CONTEXT_MENU_SEND_LINK = "sidehos-send-link";
const CONTEXT_MENU_SEND_TAB = "sidehos-send-tab";

function registerContextMenus() {
  if (!browser.contextMenus || typeof browser.contextMenus.create !== "function") {
    return;
  }
  browser.contextMenus.create({
    id: CONTEXT_MENU_SEND_LINK,
    title: "Send link to SideHos",
    contexts: ["link"],
  });
  browser.contextMenus.create({
    id: CONTEXT_MENU_SEND_TAB,
    title: "Send tab to SideHos",
    contexts: ["page", "tab"],
  });
}

function resetContextMenus() {
  if (!browser.contextMenus) {
    return;
  }
  if (typeof browser.contextMenus.removeAll === "function") {
    Promise.resolve(browser.contextMenus.removeAll())
      .catch(() => {})
      .then(() => registerContextMenus());
    return;
  }
  registerContextMenus();
}

if (browser.runtime) {
  if (browser.runtime.onInstalled && typeof browser.runtime.onInstalled.addListener === "function") {
    browser.runtime.onInstalled.addListener(() => resetContextMenus());
  }
  if (browser.runtime.onStartup && typeof browser.runtime.onStartup.addListener === "function") {
    browser.runtime.onStartup.addListener(() => resetContextMenus());
  }
}

function extractPlaylistsFromHtml(html, baseUrl) {
  if (typeof html !== "string" || !html) {
    return [];
  }
  const text = html
    .replace(/\\u002[fF]/g, "/")
    .replace(/\\u0026/gi, "&")
    .replace(/\\\//g, "/")
    .replace(/&amp;/g, "&")
    .replace(/&#38;/g, "&")
    .replace(/&#x2[fF];/g, "/")
    .replace(/&quot;/g, "\"")
    .replace(/&#34;/g, "\"")
    .replace(/\\"/g, "\"");
  const found = [];
  const push = (value) => {
    if (typeof value !== "string" || /[{}]/.test(value)) {
      return;
    }
    let absolute = "";
    try {
      absolute = new URL(value, baseUrl).href;
    } catch {
      return;
    }
    if (!/^https?:\/\//i.test(absolute) || /%7B|%7D/i.test(absolute)) {
      return;
    }
    let name = "";
    try {
      name = decodeURIComponent(new URL(absolute).pathname.split("/").pop() || "");
    } catch {
      name = "";
    }
    if (/^(?:ping|health(?:check)?)\.m3u8$/i.test(name)) {
      return;
    }
    const cleaned = stripHash(absolute).replace(/[),;]+$/, "");
    if (cleaned && !found.includes(cleaned)) {
      found.push(cleaned);
    }
  };
  const patterns = [
    /https?:\/\/[^\s"'<>]+?\.m3u8(?:\?[^\s"'<>]*)?/gi,
    /["'(=](\/\/[^\s"'<>]+?\.m3u8(?:\?[^\s"'<>]*)?)/gi,
    /["'(=](\/[^\s"'<>]+?\.m3u8(?:\?[^\s"'<>]*)?)/gi,
  ];
  for (const pattern of patterns) {
    let match;
    while ((match = pattern.exec(text)) !== null) {
      push(match[1] || match[0]);
      if (found.length >= 16) {
        return found;
      }
    }
  }
  return found;
}

function extractVideosFromHtml(html, baseUrl) {
  if (typeof html !== "string" || !html) {
    return [];
  }
  const found = [];
  const push = (value) => {
    if (typeof value !== "string" || !value.trim()) {
      return;
    }
    let absolute = "";
    try {
      absolute = new URL(value.trim(), baseUrl).href;
    } catch {
      return;
    }
    if (!/^https?:\/\//i.test(absolute)) {
      return;
    }
    const cleaned = stripHash(absolute);
    if (classifyByUrl(cleaned) !== "file") {
      return;
    }
    if (!found.includes(cleaned)) {
      found.push(cleaned);
    }
  };
  const patterns = [
    /<video\b[^>]*\bsrc\s*=\s*["']([^"']+)["']/gi,
    /<source\b[^>]*\bsrc\s*=\s*["']([^"']+)["']/gi,
    /<meta\b[^>]*\bproperty\s*=\s*["']og:video(?::url|:secure_url)?["'][^>]*\bcontent\s*=\s*["']([^"']+)["']/gi,
    /<meta\b[^>]*\bcontent\s*=\s*["']([^"']+)["'][^>]*\bproperty\s*=\s*["']og:video(?::url|:secure_url)?["']/gi,
  ];
  for (const pattern of patterns) {
    let match;
    while ((match = pattern.exec(html)) !== null) {
      push(match[1]);
    }
  }
  return found.slice(0, 8);
}

async function fetchLinkPageCandidates(url) {
  try {
    const response = await fetch(url, {
      method: "GET",
      credentials: "include",
      cache: "no-store",
      redirect: "follow",
      headers: { Accept: "text/html, application/xhtml+xml, */*" },
    });
    if (!response.ok) {
      return { title: "", playlists: [], videos: [] };
    }
    const contentType = (response.headers.get("content-type") || "").toLowerCase();
    if (contentType && !/html|text\/plain|xml/.test(contentType)) {
      return { title: "", playlists: [], videos: [] };
    }
    const html = await response.text();
    const baseUrl = response.url || url;
    const titleMatch = /<title[^>]*>([\s\S]*?)<\/title>/i.exec(html);
    const title = cleanTitle(titleMatch ? titleMatch[1].replace(/\s+/g, " ") : "");
    const playlists = extractPlaylistsFromHtml(html, baseUrl);
    const videos = extractVideosFromHtml(html, baseUrl).map((videoUrl) => ({
      url: videoUrl,
      urls: [videoUrl],
      title,
    }));
    return { title, playlists, videos };
  } catch {
    return { title: "", playlists: [], videos: [] };
  }
}

async function postAutoPayloads(payloadVideos, baseUrl) {
  let response;
  try {
    response = await fetch(`${baseUrl}/api/videos`, {
      method: "POST",
      cache: "no-store",
      headers: { "Content-Type": "application/json", Accept: "application/json" },
      body: JSON.stringify({ videos: payloadVideos }),
    });
  } catch {
    return { ok: false, message: "Couldn't reach SideHos. Is the desktop app still running?" };
  }
  let data = null;
  try {
    data = await response.json();
  } catch {
    data = null;
  }
  if (!response.ok) {
    const message = data && typeof data.error === "string"
      ? data.error
      : `SideHos returned HTTP ${response.status}.`;
    return { ok: false, message };
  }
  const result = data && Array.isArray(data.results) ? data.results[0] : null;
  if (result && result.status === "duplicate") {
    return { ok: true, duplicate: true, message: "This stream is already in SideHos." };
  }
  if (result && result.status === "rejected") {
    return {
      ok: false,
      message: typeof result.error === "string" && result.error
        ? result.error
        : "SideHos rejected this stream.",
    };
  }
  const title = cleanTitle(
    (result && typeof result.title === "string" && result.title) ||
    (payloadVideos[0] && payloadVideos[0].title) ||
    "Video",
  );
  return { ok: true, added: true, title, message: `Sent "${title}" to SideHos.` };
}

async function sendStreamsToApp(server, items, tab) {
  const panel = await fetchPanelSize(server.baseUrl);
  const targetHeight = panel ? panel.heightPixels : 0;
  const item = pickStreamForSidebar(items, targetHeight);
  if (!item) {
    return { ok: false, message: "No playable video stream was found." };
  }
  const payload = await buildPayload(item, tab);
  const result = await postAutoPayloads([payload], server.baseUrl);
  return { ...result, url: item.url, kind: item.kind, targetHeight };
}

async function sendDirectLinkToSideHos(url, tab, server) {
  const normalized = stripHash(url);
  const kind = classifyByUrl(normalized);
  if (!kind) {
    return { ok: false, message: "This link is not a direct video, HLS or DASH URL." };
  }
  const title = cleanTitle(deriveDefaultTitle({ url: normalized }));
  const linkTab = {
    id: tab && Number.isInteger(tab.id) ? tab.id : undefined,
    cookieStoreId: tab && tab.cookieStoreId ? tab.cookieStoreId : undefined,
    title,
    url: normalized,
  };
  const merged = mergeCandidates(linkTab, [{ url: normalized, kind, from: "link" }], null);
  // Probe HLS so a master playlist stays a master (SideHos picks the variant
  // from the sidebar size) and live streams keep their LIVE hint.
  const items = await enrichHlsCandidates(merged.supported, { expandMasters: false });
  return sendStreamsToApp(server, items.length > 0 ? items : merged.supported, linkTab);
}

async function sendTabToSideHos(tab) {
  if (!tab || typeof tab.url !== "string" || !/^https?:/i.test(tab.url)) {
    return { ok: false, message: "This tab can't be sent to SideHos. Open a regular website tab first." };
  }
  const server = await discoverServer();
  if (!server) {
    return { ok: false, message: "SideHos isn't running. Start the desktop app, then try again." };
  }
  if (classifyByUrl(tab.url)) {
    return sendDirectLinkToSideHos(tab.url, tab, server);
  }
  let networkCandidates = [];
  try {
    await ensureLoaded();
    const captured = await getCandidatesForTab(tab.id, tab.url);
    networkCandidates = captured.candidates;
  } catch {
    networkCandidates = [];
  }
  const scan = await scanPage(tab);
  const siteResolution = await resolveSiteStream(tab, scan, networkCandidates);
  const merged = mergeCandidates(tab, networkCandidates, scan, siteResolution);
  const items = await enrichHlsCandidates(merged.supported, { expandMasters: false });
  if (items.length === 0) {
    const siteMessage = siteResolutionMessage(siteResolution);
    if (siteMessage) {
      return { ok: false, message: `${siteMessage.title}. ${siteMessage.detail}` };
    }
    return {
      ok: false,
      message: merged.chunkCount > 0
        ? "Only stream fragments were found. Start playback on the page, then try again."
        : "No playable video stream was found on this tab.",
    };
  }
  return sendStreamsToApp(server, items, tab);
}

async function sendLinkToSideHos(linkUrl, sourceTab) {
  const url = typeof linkUrl === "string" ? linkUrl.trim() : "";
  if (!/^https?:\/\//i.test(url)) {
    return { ok: false, message: "SideHos can only take http:// or https:// links." };
  }
  const server = await discoverServer();
  if (!server) {
    return { ok: false, message: "SideHos isn't running. Start the desktop app, then try again." };
  }
  if (classifyByUrl(url)) {
    return sendDirectLinkToSideHos(url, sourceTab, server);
  }
  const cookieStoreId = sourceTab && sourceTab.cookieStoreId ? sourceTab.cookieStoreId : undefined;
  const sites = globalThis.SideHosSites;
  const room = sites ? sites.parseRoomPage(url) : null;
  if (room) {
    const linkTab = {
      id: sourceTab && Number.isInteger(sourceTab.id) ? sourceTab.id : undefined,
      cookieStoreId,
      title: `${room.siteName} - ${room.name}`,
      url: room.url || url,
    };
    const result = await sites.resolveRoomStream(room, { scan: null, candidates: [] });
    const siteResolution = { room, result: result || { status: "not-found" } };
    const merged = mergeCandidates(linkTab, [], null, siteResolution);
    const items = await enrichHlsCandidates(merged.supported, { expandMasters: false });
    if (items.length === 0) {
      const siteMessage = siteResolutionMessage(siteResolution);
      return {
        ok: false,
        message: siteMessage
          ? `${siteMessage.title}. ${siteMessage.detail}`
          : "No playable stream was found for this link.",
      };
    }
    return sendStreamsToApp(server, items, linkTab);
  }
  // Generic page link: read the link's HTML for playlists or <video> sources.
  // Pages that build a blob: player only work from the open tab.
  const page = await fetchLinkPageCandidates(url);
  if (page.playlists.length === 0 && page.videos.length === 0) {
    return {
      ok: false,
      message: "No playable video stream was found at this link. Open the link, then right-click the page and choose \"Send tab to SideHos\".",
    };
  }
  const linkTab = {
    id: sourceTab && Number.isInteger(sourceTab.id) ? sourceTab.id : undefined,
    cookieStoreId,
    title: page.title || url,
    url,
  };
  const merged = mergeCandidates(
    linkTab,
    [],
    { title: page.title, videos: page.videos, resources: [], playlists: page.playlists },
    null,
  );
  const items = await enrichHlsCandidates(merged.supported, { expandMasters: false });
  if (items.length === 0) {
    return { ok: false, message: "No playable video stream was found at this link." };
  }
  return sendStreamsToApp(server, items, linkTab);
}

async function notifyAutoSendResult(result) {
  if (!browser.notifications || typeof browser.notifications.create !== "function") {
    return;
  }
  const message = result && typeof result.message === "string" && result.message
    ? result.message
    : "Done.";
  const iconUrl = browser.runtime && typeof browser.runtime.getURL === "function"
    ? browser.runtime.getURL("icons/icon-128.png")
    : "icons/icon-128.png";
  try {
    await browser.notifications.create("sidehos-send-result", {
      type: "basic",
      iconUrl,
      title: "SideHos",
      message,
    });
  } catch {
    // Notifications are best-effort feedback.
  }
}

async function onContextMenuClicked(info, tab) {
  if (!info || typeof info !== "object") {
    return undefined;
  }
  if (info.menuItemId === CONTEXT_MENU_SEND_LINK) {
    const result = await sendLinkToSideHos(info.linkUrl, tab || info.tab || null);
    await notifyAutoSendResult(result);
    return result;
  }
  if (info.menuItemId === CONTEXT_MENU_SEND_TAB) {
    let targetTab = tab || info.tab || null;
    if (!targetTab && Number.isInteger(info.tabId)) {
      try {
        targetTab = await browser.tabs.get(info.tabId);
      } catch {
        targetTab = null;
      }
    }
    if (!targetTab) {
      try {
        const tabs = await browser.tabs.query({ active: true, currentWindow: true });
        targetTab = tabs && tabs[0] ? tabs[0] : null;
      } catch {
        targetTab = null;
      }
    }
    const result = await sendTabToSideHos(targetTab);
    await notifyAutoSendResult(result);
    return result;
  }
  return undefined;
}

if (browser.contextMenus &&
    browser.contextMenus.onClicked &&
    typeof browser.contextMenus.onClicked.addListener === "function") {
  browser.contextMenus.onClicked.addListener((info, tab) => {
    void onContextMenuClicked(info, tab);
  });
}
