/*
 * SideHos popup.
 *
 * Finds the local SideHos bridge, merges candidates reported by the
 * background event page with what the page DOM exposes, enriches each video
 * with cookies and headers, and posts the selection to the app.
 */

"use strict";

const PORTS = [47831, 47832, 47833, 47834, 47835];
const MAX_BATCH = 20;

const DIRECT_EXTENSIONS = new Set([
  ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".avi", ".flv", ".ogv", ".3gp",
  ".mpg", ".mpeg",
]);

// Containers used as HLS/DASH fragments (or presentation extras), not whole
// files that should be offered as standalone videos.
const SEGMENT_URL_EXTENSIONS = new Set([
  ".ts", ".m2ts", ".mts", ".m4s", ".m4a", ".m4f", ".aac", ".cmfv", ".cmfa",
  ".key", ".vtt", ".srt", ".part", ".tmp",
]);

const FORBIDDEN_HEADER_NAMES = new Set([
  "host", "content-length", "transfer-encoding", "connection", "keep-alive",
  "proxy-connection", "upgrade", "te", "trailer", "range", "if-range",
  "accept-encoding", "cookie", "authorization", "referer", "origin",
  "user-agent",
]);

const GENERIC_TITLES = new Set([
  "video", "videos", "video player", "player", "watch", "watch video",
  "media", "stream", "streaming", "untitled", "home", "index",
]);

const GENERIC_FILE_NAMES = /^(master|index|playlist|manifest|main|video|media|stream|chunklist|prog_index)$/i;

const PLAYLIST_PROBE_LIMIT = 16;
const MAX_EXTRA_VARIANT_PROBES = 24;
const PLAYLIST_PROBE_TIMEOUT_MS = 4500;
const MAX_SEGMENT_FILE_BYTES = 16 * 1024 * 1024;

// Filenames commonly used by HLS/DASH segments. Used only to hide stray
// segment files when the tab also exposes a playlist.
const SEGMENT_FILE_NAME =
  /^(?:init|seg|segment|chunk|fragment|frag|part|slice|piece|fileSequence)[-_]?\d*(?:[-_](?:stream|video|audio)\d+)?(?:[-_]\d+)?(?:\.(?:mp4|m4v|m4s|ts|aac))?$/i;
const NUMERIC_FILE_NAME = /^\d+(?:\.(?:mp4|m4v|m4s|ts|aac))?$/i;

const SEGMENT_CONTENT_TYPES = new Set([
  "video/mp2t",
  "video/iso.segment",
  "audio/iso.segment",
  "video/vnd.dlna.mpeg-tts",
]);

const state = {
  tab: null,
  baseUrl: "",
  port: 0,
  version: "",
  connected: false,
  loading: true,
  busy: false,
  supported: [],
  unsupported: [],
  statusByUrl: new Map(),
  chunkCount: 0,
  notice: null,
  pageTitle: "",
  siteResolution: null,
};

let els = {};

document.addEventListener("DOMContentLoaded", () => {
  els = {
    pageTitle: document.getElementById("pageTitle"),
    refreshBtn: document.getElementById("refreshBtn"),
    connectionDot: document.getElementById("connectionDot"),
    connectionText: document.getElementById("connectionText"),
    connectionDetail: document.getElementById("connectionDetail"),
    disconnectedState: document.getElementById("disconnectedState"),
    disconnectedTitle: document.getElementById("disconnectedTitle"),
    disconnectedDetail: document.getElementById("disconnectedDetail"),
    retryBtn: document.getElementById("retryBtn"),
    connectedContent: document.getElementById("connectedContent"),
    summaryText: document.getElementById("summaryText"),
    addAllBtn: document.getElementById("addAllBtn"),
    noticeBox: document.getElementById("noticeBox"),
    videoList: document.getElementById("videoList"),
    unsupportedSection: document.getElementById("unsupportedSection"),
    unsupportedList: document.getElementById("unsupportedList"),
  };

  els.refreshBtn.addEventListener("click", () => {
    void refreshAll(true);
  });
  els.retryBtn.addEventListener("click", () => {
    void refreshAll(true);
  });
  els.addAllBtn.addEventListener("click", () => {
    void addAll();
  });

  void refreshAll(true);
});

/* ---------- Small helpers ---------- */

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

function cleanTitle(value) {
  if (typeof value !== "string") {
    return "";
  }
  const cleaned = value
    .replace(/[\u0000-\u001f\u007f]+/g, " ")
    .replace(/\s+/g, " ")
    .trim()
    // Browser tabs prefix unread counts, e.g. "(7) Model - Site".
    .replace(/^\(\d+\)\s+/, "");
  return cleaned.length > 180 ? cleaned.slice(0, 180).trim() : cleaned;
}

function isNoisePlaylistUrl(url) {
  const name = fileNameOf(url);
  return /^(?:ping|health(?:check)?)\.m3u8$/i.test(name);
}

function canonicalizeStripchatHlsUrl(url) {
  const sites = globalThis.SideHosSites;
  if (!sites || typeof sites.canonicalizeStripchatHlsUrl !== "function") {
    return "";
  }
  return sites.canonicalizeStripchatHlsUrl(url) || "";
}

function isGenericTitle(value) {
  return !value || GENERIC_TITLES.has(value.toLowerCase());
}

function hostOf(url) {
  try {
    return new URL(url).host;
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

function extensionOf(url) {
  const name = fileNameOf(url).toLowerCase();
  const dot = name.lastIndexOf(".");
  return dot >= 0 ? name.slice(dot) : "";
}

function directoryOf(url) {
  try {
    const parsed = new URL(url);
    const index = parsed.pathname.lastIndexOf("/");
    return parsed.origin + parsed.pathname.slice(0, index + 1);
  } catch {
    return "";
  }
}

function urlParts(url) {
  try {
    const parsed = new URL(url);
    const index = parsed.pathname.lastIndexOf("/");
    return {
      origin: parsed.origin,
      dir: index > 0 ? parsed.origin + parsed.pathname.slice(0, index + 1) : "",
      pathKey: `${parsed.origin}${parsed.pathname}`,
    };
  } catch {
    return null;
  }
}

function pathKeyOf(url) {
  const parts = urlParts(url);
  return parts ? parts.pathKey : url;
}

function resolvePlaylistUrl(baseUrl, value) {
  const trimmed = typeof value === "string" ? value.trim() : "";
  if (!trimmed) {
    return "";
  }
  try {
    return stripHash(new URL(trimmed, baseUrl).href);
  } catch {
    return "";
  }
}

function attributeUri(line) {
  const match = /(?:^|[^A-Za-z0-9_-])URI="([^"]*)"/i.exec(line);
  return match ? match[1] : "";
}

function positiveNumber(value) {
  const number = Number(value);
  return Number.isFinite(number) && number > 0 ? Math.round(number) : 0;
}

/** Parses an HLS attribute list while keeping commas inside quoted strings. */
function parseAttributeList(value) {
  const attributes = {};
  const text = String(value || "");
  let index = 0;
  while (index < text.length) {
    while (index < text.length && (text[index] === "," || text[index] === " " || text[index] === "\t")) {
      index += 1;
    }
    if (index >= text.length) {
      break;
    }
    const equals = text.indexOf("=", index);
    if (equals < 0) {
      break;
    }
    const key = text.slice(index, equals).trim().toUpperCase();
    index = equals + 1;
    let attributeValue = "";
    if (text[index] === '"') {
      index += 1;
      const start = index;
      while (index < text.length && text[index] !== '"') {
        index += 1;
      }
      attributeValue = text.slice(start, index);
      if (text[index] === '"') {
        index += 1;
      }
    } else {
      const start = index;
      while (index < text.length && text[index] !== ",") {
        index += 1;
      }
      attributeValue = text.slice(start, index).trim();
    }
    if (key) {
      attributes[key] = attributeValue;
    }
  }
  return attributes;
}

function parseResolutionAttribute(value) {
  const match = /^(\d+)\s*x\s*(\d+)$/i.exec(String(value || "").trim());
  if (!match) {
    return { width: 0, height: 0 };
  }
  return { width: positiveNumber(match[1]), height: positiveNumber(match[2]) };
}

function resolutionLabelFor(item) {
  if (!item) {
    return "";
  }
  if (item.height > 0) {
    return `${item.height}p`;
  }
  if (typeof item.name === "string" && item.name.trim()) {
    return item.name.trim();
  }
  if (item.bandwidth > 0) {
    return `${Math.round(item.bandwidth / 1000)} kbps`;
  }
  return "";
}

/**
 * Parses an HLS playlist the way ShowMo's ParseMasterPlaylist /
 * ParseMediaPlaylist do: master playlists yield variant/rendition URLs (plus
 * resolution metadata for #EXT-X-STREAM-INF variants), media playlists yield
 * segment/init/key URLs and a live flag (no #EXT-X-ENDLIST).
 */
function parseHlsPlaylist(text, baseUrl) {
  if (typeof text !== "string" || !text.includes("#EXTM3U")) {
    return null;
  }

  const lines = text.split(/\r?\n/).map((line) => line.trim());
  const variants = [];
  const streamVariants = [];
  const variantDetails = [];
  const segments = [];
  let expectVariant = false;
  let pendingVariant = null;
  let expectSegment = false;
  let hasExtinf = false;
  let hasEndlist = false;

  const pushUnique = (list, value) => {
    const resolved = resolvePlaylistUrl(baseUrl, value);
    if (resolved && !list.includes(resolved)) {
      list.push(resolved);
      return resolved;
    }
    return resolved;
  };

  for (const line of lines) {
    if (!line) {
      continue;
    }
    if (line.startsWith("#")) {
      if (line.startsWith("#EXT-X-STREAM-INF:")) {
        expectVariant = true;
        const attributes = parseAttributeList(line.slice("#EXT-X-STREAM-INF:".length));
        const resolution = parseResolutionAttribute(attributes.RESOLUTION);
        pendingVariant = {
          url: "",
          width: resolution.width,
          height: resolution.height,
          bandwidth: positiveNumber(attributes.BANDWIDTH || attributes["AVERAGE-BANDWIDTH"]),
          averageBandwidth: positiveNumber(attributes["AVERAGE-BANDWIDTH"]),
          name: attributes.NAME || "",
          codecs: attributes.CODECS || "",
          frameRate: positiveNumber(attributes["FRAME-RATE"]),
          videoRange: attributes["VIDEO-RANGE"] || "",
        };
      } else if (line.startsWith("#EXT-X-MEDIA:") || line.startsWith("#EXT-X-I-FRAME-STREAM-INF:")) {
        const uri = attributeUri(line);
        if (uri) {
          pushUnique(variants, uri);
        }
      } else if (
        line.startsWith("#EXT-X-MAP:") ||
        line.startsWith("#EXT-X-KEY:") ||
        line.startsWith("#EXT-X-PART:") ||
        line.startsWith("#EXT-X-PRELOAD-HINT:")
      ) {
        const uri = attributeUri(line);
        if (uri) {
          pushUnique(segments, uri);
        }
      } else if (line.startsWith("#EXTINF:")) {
        hasExtinf = true;
        expectSegment = true;
      } else if (line.startsWith("#EXT-X-ENDLIST")) {
        hasEndlist = true;
      }
      continue;
    }

    if (expectVariant) {
      const resolved = resolvePlaylistUrl(baseUrl, line);
      pushUnique(variants, line);
      pushUnique(streamVariants, line);
      if (resolved && pendingVariant && !variantDetails.some((detail) => detail.url === resolved)) {
        variantDetails.push({ ...pendingVariant, url: resolved });
      }
      pendingVariant = null;
      expectVariant = false;
    } else if (expectSegment) {
      pushUnique(segments, line);
      expectSegment = false;
    }
  }

  const isMaster = variants.length > 0 && !hasExtinf;
  const isMedia = !isMaster && hasExtinf;
  if (!isMaster && !isMedia) {
    return null;
  }
  return {
    isMaster,
    isMedia,
    isLive: isMedia && !hasEndlist,
    variants,
    streamVariants,
    variantDetails,
    segments,
  };
}

/**
 * Fetches an HLS playlist and verifies it starts with #EXTM3U (ShowMo's Probe).
 * Cookies are included so token-protected manifests load the same way they do
 * in the tab. Returns { status: "ok" | "not-playlist" | "http-error" | "unreachable" }.
 */
async function probeHlsPlaylist(url) {
  if (!isHttpUrl(url)) {
    return { status: "invalid" };
  }
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), PLAYLIST_PROBE_TIMEOUT_MS);
  try {
    const response = await fetch(url, {
      method: "GET",
      credentials: "include",
      cache: "no-store",
      redirect: "follow",
      headers: { Accept: "application/vnd.apple.mpegurl, application/x-mpegurl, text/plain, */*" },
      signal: controller.signal,
    });
    if (!response.ok) {
      return { status: "http-error", code: response.status };
    }
    const contentType = (response.headers.get("content-type") || "").toLowerCase();
    if (/^(video|audio|image)\//.test(contentType)) {
      return { status: "not-playlist" };
    }
    const length = Number.parseInt(response.headers.get("content-length") || "", 10);
    if (Number.isFinite(length) && length > 4 * 1024 * 1024) {
      return { status: "not-playlist" };
    }
    const text = await response.text();
    const info = parseHlsPlaylist(text, response.url || url);
    if (!info) {
      return { status: "not-playlist" };
    }
    return { status: "ok", info, finalUrl: stripHash(response.url || url) };
  } catch {
    return { status: "unreachable" };
  } finally {
    clearTimeout(timer);
  }
}

function isSourceOnly(item) {
  return item.from.length > 0 && item.from.every((origin) => origin === "source");
}

/**
 * Turns a site resolver's failure/status result into popup copy. Resolved
 * rooms return null because they are handled as ordinary stream candidates.
 */
function siteResolutionMessage(siteResolution) {
  if (!siteResolution || !siteResolution.result || siteResolution.result.status === "resolved") {
    return null;
  }
  const result = siteResolution.result;
  const room = siteResolution.room || {};
  const siteName = room.siteName || "Room";
  const detail = typeof result.detail === "string" ? result.detail : "";
  switch (result.status) {
    case "offline":
      return {
        summary: "Stream is offline",
        title: `${siteName} room is offline`,
        detail: detail || "This room is not live right now. Start the stream or try another room.",
      };
    case "private":
      return {
        summary: "Stream is not public",
        title: `${siteName} room isn't public`,
        detail: detail || "This room is in a private or group show, so there is no public stream to send.",
      };
    case "error":
      return {
        summary: "Couldn't resolve stream",
        title: `${siteName} lookup failed`,
        detail: detail || "The site did not answer. Start playback in the tab and press refresh to try again.",
      };
    case "unavailable":
    case "not-found":
    default:
      return {
        summary: "No playable stream",
        title: `No playable ${siteName} stream found`,
        detail: detail || "The site did not return a public live stream for this room.",
      };
  }
}

/** Runs the ShowMo-style room resolver for supported sites. */
async function resolveSiteStream(tab, scan, networkCandidates = []) {
  const sites = globalThis.SideHosSites;
  if (!sites || !tab || typeof tab.url !== "string") {
    return null;
  }
  const room = sites.parseRoomPage(tab.url);
  if (!room) {
    return null;
  }
  const result = await sites.resolveRoomStream(room, {
    scan: scan || null,
    candidates: Array.isArray(networkCandidates) ? networkCandidates : [],
  });
  return { room, result: result || { status: "not-found" } };
}

function looksLikeSegmentFile(url) {
  const name = fileNameOf(url);
  return SEGMENT_FILE_NAME.test(name) || NUMERIC_FILE_NAME.test(name);
}

function isScriptFetched(item) {
  if (item.resourceType === "xmlhttprequest" || item.resourceType === "other") {
    return true;
  }
  if (item.resourceType) {
    return false;
  }
  return item.initiatorType === "fetch" ||
    item.initiatorType === "xmlhttprequest" ||
    item.initiatorType === "beacon" ||
    item.initiatorType === "other";
}

/**
 * True when the browser loaded the URL directly as media (a <video>/<source>
 * element, a media/object/main_frame network request, or a Resource Timing
 * video/audio entry). Those are whole files or single-file streams, not the
 * XHR/fetch segment traffic an MSE player pulls.
 */
function hasWholeFileEvidence(item) {
  if (item.wholeFile) {
    return true;
  }
  if (item.resourceType === "media" || item.resourceType === "object" || item.resourceType === "main_frame") {
    return true;
  }
  if (item.initiatorType === "video" || item.initiatorType === "audio") {
    return true;
  }
  // A 206 on a non-script request is a seek/range read of a media element.
  return item.httpStatus === 206 && !isScriptFetched(item);
}

/**
 * True when a "file" candidate is almost certainly a fragment of an adaptive
 * stream rather than a whole video. Such candidates are never presented or
 * sent; only playlists (hls/dash) or whole files with direct media evidence
 * are passed to SideHos.
 */
function isChunkFileCandidate(item) {
  if (item.kind !== "file" || hasWholeFileEvidence(item)) {
    return false;
  }
  const contentType = (item.contentType || "").toLowerCase().split(";")[0].trim();
  const mediaLikeType = contentType === "" ||
    contentType.startsWith("video/") ||
    contentType.startsWith("audio/") ||
    contentType === "application/octet-stream" ||
    contentType === "binary/octet-stream" ||
    contentType === "application/binary";
  if (!mediaLikeType) {
    return false;
  }
  if (SEGMENT_URL_EXTENSIONS.has(extensionOf(item.url)) ||
      looksLikeSegmentFile(item.url) ||
      SEGMENT_CONTENT_TYPES.has(contentType)) {
    return true;
  }
  if (!isScriptFetched(item)) {
    return false;
  }
  // Script fetches (XHR/fetch) of small or unknown-size video responses are
  // how MSE players pull HLS/DASH segments, even when segment names are
  // opaque. Large script-fetched files are kept as whole downloads.
  const hasSize = Number.isFinite(item.sizeBytes) && item.sizeBytes > 0;
  return !hasSize || item.sizeBytes <= MAX_SEGMENT_FILE_BYTES;
}

/**
 * Probes captured HLS candidates, verifies page-source playlists, and uses
 * parsed master/media playlists to drop variant playlists and segment files.
 */
/**
 * Keeps one variant per resolution and prefers the highest bitrate within a
 * resolution (ShowMo's SelectVariant tie-break for a target height).
 */
function chooseResolutionVariants(details) {
  const byResolution = new Map();
  const chosen = [];
  for (const detail of details || []) {
    if (!detail || !isHttpUrl(detail.url)) {
      continue;
    }
    const width = positiveNumber(detail.width);
    const height = positiveNumber(detail.height);
    const bandwidth = positiveNumber(detail.bandwidth || detail.averageBandwidth);
    const name = typeof detail.name === "string" ? detail.name.trim() : "";
    const candidate = { ...detail, width, height, bandwidth, name };
    const key = height > 0
      ? `h:${height}`
      : width > 0
        ? `w:${width}`
        : name
          ? `n:${name.toLowerCase()}`
          : `u:${candidate.url}`;
    const existingIndex = byResolution.get(key);
    if (existingIndex === undefined) {
      byResolution.set(key, chosen.length);
      chosen.push(candidate);
    } else if (bandwidth > (chosen[existingIndex].bandwidth || 0)) {
      chosen[existingIndex] = candidate;
    }
  }
  return chosen;
}

function sortVariantsByResolution(details) {
  return [...details].sort((a, b) => {
    const heightDiff = (b.height || 0) - (a.height || 0);
    if (heightDiff !== 0) {
      return heightDiff;
    }
    return (b.bandwidth || 0) - (a.bandwidth || 0);
  });
}

function mergeDuplicateItems(items) {
  const byUrl = new Map();
  const result = [];
  for (const item of items) {
    const existing = byUrl.get(item.url);
    if (!existing) {
      byUrl.set(item.url, item);
      result.push(item);
      continue;
    }
    for (const origin of item.from || []) {
      if (!existing.from.includes(origin)) {
        existing.from.push(origin);
      }
    }
    for (const field of [
      "title", "poster", "durationSeconds", "width", "height", "bandwidth", "name",
      "contentType", "sizeBytes", "resourceType", "httpStatus", "initiatorType",
      "referer", "origin", "userAgent", "authorization", "cookie", "siteId", "siteName",
      "resolutionLabel",
    ]) {
      if (!existing[field] && item[field]) {
        existing[field] = item[field];
      }
    }
    if (item.wholeFile) {
      existing.wholeFile = true;
    }
    if (item.isLive) {
      existing.isLive = true;
    }
    if (item.headers && typeof item.headers === "object") {
      existing.headers = { ...(item.headers || {}), ...(existing.headers || {}) };
    }
    if (item.playlistType === "master" && existing.playlistType !== "master") {
      existing.playlistType = "master";
    } else if (item.playlistType === "media" && !existing.playlistType) {
      existing.playlistType = "media";
    }
  }
  return result;
}

async function enrichHlsCandidates(items) {
  const hls = items.filter((item) => item.kind === "hls");
  if (hls.length === 0) {
    return items;
  }

  // Probe playlists seen on the wire before strings found in page source.
  const ordered = [...hls].sort((a, b) => {
    const sourceRank = (isSourceOnly(a) ? 1 : 0) - (isSourceOnly(b) ? 1 : 0);
    return sourceRank !== 0 ? sourceRank : a.firstSeen - b.firstSeen;
  });
  const toProbe = ordered.slice(0, PLAYLIST_PROBE_LIMIT);
  const probes = await Promise.all(toProbe.map((item) => probeHlsPlaylist(item.url)));
  const probeByUrl = new Map();
  toProbe.forEach((item, index) => probeByUrl.set(item.url, probes[index]));

  const removed = new Set();
  const variantOwners = new Map();
  const masterVariants = new Map();
  const segmentKeys = new Set();
  const segmentHosts = new Set();
  const segmentDirs = new Set();

  const recordSegments = (info) => {
    for (const segment of info.segments) {
      segmentKeys.add(segment);
      segmentKeys.add(pathKeyOf(segment));
      const parts = urlParts(segment);
      if (parts) {
        segmentHosts.add(parts.origin);
        if (parts.dir) {
          segmentDirs.add(parts.dir);
        }
      }
    }
  };

  for (const item of hls) {
    const probe = probeByUrl.get(item.url);
    if (!probe || probe.status !== "ok") {
      // Page-source URLs only count when ShowMo-style probing proves they are
      // playlists; network/DOM candidates stay even if probing was blocked.
      if (isSourceOnly(item)) {
        removed.add(item.url);
      }
      continue;
    }

    const info = probe.info;
    item.playlistType = info.isMaster ? "master" : "media";
    // Master playlists have no media markers, so never clear a LIVE flag the
    // site resolver already supplied until a variant proves VOD.
    item.isLive = Boolean(info.isLive) || (info.isMaster && Boolean(item.isLive));

    if (info.isMaster) {
      const masterKey = pathKeyOf(item.url);
      // Captured variant/rendition playlists are represented by the master.
      for (const variant of info.variants || []) {
        if (variant === item.url) {
          continue;
        }
        variantOwners.set(variant, item);
        const variantKey = pathKeyOf(variant);
        if (variantKey !== masterKey) {
          variantOwners.set(variantKey, item);
        }
      }
      let details = Array.isArray(info.variantDetails) ? info.variantDetails : [];
      if (details.length === 0 && Array.isArray(info.streamVariants)) {
        details = info.streamVariants.map((url) => ({ url, width: 0, height: 0, bandwidth: 0, name: "" }));
      }
      details = details.filter((detail) => detail && detail.url && detail.url !== item.url);
      if (details.length > 0) {
        masterVariants.set(item, details);
      }
    }

    recordSegments(info);
  }

  // Drop variant/rendition playlists referenced by a retained master playlist.
  for (const item of hls) {
    if (removed.has(item.url) || item.playlistType === "master") {
      continue;
    }
    const owner = variantOwners.get(item.url) || variantOwners.get(pathKeyOf(item.url));
    if (owner && owner !== item) {
      // If the browser was playing a live media variant of this master, the
      // master inherits the LIVE marker even though master playlists have no
      // #EXTINF/#EXT-X-ENDLIST lines of their own.
      if (item.isLive) {
        owner.isLive = true;
      }
      removed.add(item.url);
    }
  }

  // A master playlist alone does not say whether its stream is live, whether
  // each variant is playable, or where its segments live. Probe every variant
  // that was not already captured (ShowMo probes the selected variant too).
  const extraTargets = [];
  const extraProbeByUrl = new Map();
  for (const [master, details] of masterVariants) {
    if (removed.has(master.url)) {
      continue;
    }
    for (const detail of details) {
      const existing = probeByUrl.get(detail.url) || extraProbeByUrl.get(detail.url);
      if (existing) {
        if (existing.status === "ok" && existing.info && existing.info.isLive) {
          master.isLive = true;
        }
        continue;
      }
      if (extraTargets.length < MAX_EXTRA_VARIANT_PROBES) {
        extraTargets.push({ master, variant: detail.url });
      }
    }
  }
  const extraProbes = await Promise.all(extraTargets.map((target) => probeHlsPlaylist(target.variant)));
  extraTargets.forEach((target, index) => {
    const probe = extraProbes[index];
    extraProbeByUrl.set(target.variant, probe);
    if (!probe || probe.status !== "ok") {
      return;
    }
    if (probe.info.isLive) {
      target.master.isLive = true;
    }
    recordSegments(probe.info);
  });

  // Expand each master playlist into one playable stream per resolution.
  const output = [];
  for (const item of items) {
    if (removed.has(item.url)) {
      continue;
    }
    if (item.playlistType !== "master") {
      const owner = variantOwners.get(item.url) || variantOwners.get(pathKeyOf(item.url));
      if (owner && owner !== item) {
        // Captured variant of a master; the expanded master emits it instead.
        continue;
      }
    }
    if (item.kind === "hls" && item.playlistType === "master" && masterVariants.has(item)) {
      const chosen = sortVariantsByResolution(chooseResolutionVariants(masterVariants.get(item)));
      const isClearlyBroken = (probe) => Boolean(probe) && (
        probe.status === "invalid" ||
        probe.status === "not-playlist" ||
        (probe.status === "http-error" && [404, 410].includes(probe.code))
      );
      const verified = chosen.filter((detail) => {
        const probe = probeByUrl.get(detail.url) || extraProbeByUrl.get(detail.url);
        return !isClearlyBroken(probe);
      });
      const picked = verified.length > 0 ? verified : chosen;
      if (picked.length === 0) {
        output.push(item);
        continue;
      }
      picked.forEach((detail, index) => {
        const variantProbe = probeByUrl.get(detail.url) || extraProbeByUrl.get(detail.url);
        removed.delete(detail.url);
        const variant = {
          ...item,
          url: detail.url,
          width: positiveNumber(detail.width),
          height: positiveNumber(detail.height),
          bandwidth: positiveNumber(detail.bandwidth || detail.averageBandwidth),
          name: typeof detail.name === "string" ? detail.name : "",
          playlistType: "variant",
          isLive: variantProbe && variantProbe.status === "ok"
            ? (Boolean(variantProbe.info.isLive) || Boolean(item.isLive))
            : Boolean(item.isLive),
          firstSeen: item.firstSeen + (index + 1) / 1000,
        };
        const label = resolutionLabelFor(variant);
        if (label) {
          variant.resolutionLabel = label;
          const baseTitle = typeof item.title === "string" ? item.title.trim() : "";
          if (baseTitle && !baseTitle.includes(label)) {
            variant.title = cleanTitle(`${baseTitle} · ${label}`);
          } else {
            variant.title = baseTitle || label;
          }
        }
        output.push(variant);
      });
      continue;
    }
    output.push(item);
  }

  const deduped = mergeDuplicateItems(output);
  const retainedHls = deduped.filter((item) => item.kind === "hls" && !removed.has(item.url));
  const playlistHosts = new Set();
  const playlistDirs = new Set();
  for (const item of retainedHls) {
    const parts = urlParts(item.url);
    if (parts) {
      playlistHosts.add(parts.origin);
      if (parts.dir) {
        playlistDirs.add(parts.dir);
      }
    }
  }

  for (const item of deduped) {
    if (item.kind !== "file" || removed.has(item.url) || hasWholeFileEvidence(item)) {
      continue;
    }
    const key = pathKeyOf(item.url);
    if (segmentKeys.has(item.url) || segmentKeys.has(key)) {
      removed.add(item.url);
      continue;
    }
    if (retainedHls.length === 0) {
      continue;
    }
    const parts = urlParts(item.url);
    if (!parts) {
      continue;
    }
    const inPlaylistDir = [...playlistDirs].some((dir) => parts.dir && parts.dir.startsWith(dir)) ||
      [...segmentDirs].some((dir) => parts.dir && parts.dir.startsWith(dir));
    const onKnownHost = playlistHosts.has(parts.origin) || segmentHosts.has(parts.origin) ||
      inPlaylistDir;
    if (!onKnownHost) {
      continue;
    }
    if (looksLikeSegmentFile(item.url)) {
      removed.add(item.url);
      continue;
    }
    const contentType = (item.contentType || "").toLowerCase();
    const videoLike = contentType.startsWith("video/") ||
      contentType === "application/octet-stream" ||
      contentType === "binary/octet-stream" ||
      contentType === "";
    const small = Number.isFinite(item.sizeBytes) && item.sizeBytes > 0 && item.sizeBytes <= MAX_SEGMENT_FILE_BYTES;
    if (inPlaylistDir && videoLike && small) {
      removed.add(item.url);
    }
  }

  const kindRank = { hls: 0, dash: 1, file: 2, auto: 3 };
  const playlistRank = (item) => (
    item.playlistType === "master" ? 0 : item.playlistType === "media" || item.playlistType === "variant" ? 1 : 2
  );
  const result = deduped
    .filter((item) => !removed.has(item.url))
    .sort((a, b) => {
      const rank = (kindRank[a.kind] ?? 9) - (kindRank[b.kind] ?? 9);
      if (rank !== 0) {
        return rank;
      }
      if (a.kind === "hls") {
        const diff = playlistRank(a) - playlistRank(b);
        if (diff !== 0) {
          return diff;
        }
      }
      return a.firstSeen - b.firstSeen;
    });
  return pruneHlsVariants(result);
}

function classifyByUrl(url) {
  try {
    const parsed = new URL(url);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      return null;
    }
  } catch {
    return null;
  }

  const ext = extensionOf(url);
  if (ext === ".m3u8" || ext === ".m3u") {
    return "hls";
  }
  if (ext === ".mpd") {
    return "dash";
  }
  if (DIRECT_EXTENSIONS.has(ext)) {
    return "file";
  }
  return null;
}

function isHttpUrl(value) {
  return typeof value === "string" && /^https?:\/\//i.test(value);
}

function formatBytes(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) {
    return "";
  }
  const units = ["B", "KB", "MB", "GB", "TB"];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  const digits = value >= 100 || unit === 0 ? 0 : value >= 10 ? 1 : 2;
  return `${value.toFixed(digits)} ${units[unit]}`;
}

function formatDuration(seconds) {
  if (!Number.isFinite(seconds) || seconds <= 0) {
    return "";
  }
  const total = Math.round(seconds);
  const hours = Math.floor(total / 3600);
  const minutes = Math.floor((total % 3600) / 60);
  const secs = total % 60;
  const pad = (n) => String(n).padStart(2, "0");
  return hours > 0 ? `${hours}:${pad(minutes)}:${pad(secs)}` : `${minutes}:${pad(secs)}`;
}

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) {
    node.className = className;
  }
  if (text !== undefined && text !== null) {
    node.textContent = text;
  }
  return node;
}

function truncated(text, max) {
  return text.length > max ? `${text.slice(0, max - 1)}…` : text;
}

function warningIcon() {
  const namespace = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(namespace, "svg");
  svg.setAttribute("viewBox", "0 0 16 16");
  svg.setAttribute("width", "13");
  svg.setAttribute("height", "13");
  svg.setAttribute("aria-hidden", "true");
  const path = document.createElementNS(namespace, "path");
  path.setAttribute("d", "M8 1.7 14.4 13H1.6L8 1.7Z M8 6v3.4 M8 11.1v.1");
  path.setAttribute("fill", "none");
  path.setAttribute("stroke", "currentColor");
  path.setAttribute("stroke-width", "1.5");
  path.setAttribute("stroke-linejoin", "round");
  path.setAttribute("stroke-linecap", "round");
  svg.append(path);
  return svg;
}

/* ---------- Talking to the SideHos desktop app ---------- */

async function probePort(port) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 900);
  try {
    const response = await fetch(`http://127.0.0.1:${port}/api/health`, {
      method: "GET",
      cache: "no-store",
      headers: { Accept: "application/json" },
      signal: controller.signal,
    });
    if (!response.ok) {
      return null;
    }
    const data = await response.json();
    if (data && data.ok === true && data.app === "SideHos") {
      return {
        port,
        baseUrl: `http://127.0.0.1:${port}`,
        version: typeof data.version === "string" ? data.version : "",
      };
    }
  } catch {
    // Port closed, timed out, or not SideHos.
  } finally {
    clearTimeout(timer);
  }
  return null;
}

async function discoverServer() {
  const results = await Promise.all(PORTS.map((port) => probePort(port)));
  const found = results.filter(Boolean).sort((a, b) => a.port - b.port);
  return found[0] || null;
}

async function loadExistingQueue() {
  if (!state.baseUrl) {
    return [];
  }
  const response = await fetch(`${state.baseUrl}/api/videos`, {
    cache: "no-store",
    headers: { Accept: "application/json" },
  });
  if (!response.ok) {
    return [];
  }
  const data = await response.json();
  return Array.isArray(data) ? data : [];
}

/* ---------- Collecting candidates ---------- */

async function fetchNetworkCandidates(tab) {
  try {
    const response = await browser.runtime.sendMessage({
      type: "sidehos:getCandidates",
      tabId: tab.id,
      pageUrl: tab.url || "",
    });
    return response && Array.isArray(response.candidates) ? response.candidates : [];
  } catch {
    return [];
  }
}

async function scanPage(tab) {
  if (!tab || tab.id == null) {
    return null;
  }
  if (!/^(https?|file):/i.test(tab.url || "")) {
    return null;
  }

  try {
    await browser.scripting.executeScript({
      target: { tabId: tab.id },
      files: ["content.js"],
    });
  } catch {
    // Cannot inject on this page (restricted or missing host access); the
    // background network candidates may still be available.
  }

  try {
    const response = await browser.tabs.sendMessage(tab.id, { type: "sidehos:scan" });
    if (response && typeof response === "object") {
      return response;
    }
  } catch {
    // No content script receiver; ignore.
  }
  return null;
}

function pruneHlsVariants(items) {
  const hls = items.filter((item) => item.kind === "hls");
  if (hls.length < 2) {
    return items;
  }

  const removed = new Set();
  for (const ancestor of hls) {
    // Parsed masters and per-resolution variants were already resolved
    // explicitly; don't apply the directory heuristic to them and risk hiding
    // a real resolution stream.
    if (ancestor.playlistType === "master" || ancestor.playlistType === "variant") {
      continue;
    }
    const ancestorDir = directoryOf(ancestor.url);
    if (!ancestorDir) {
      continue;
    }
    for (const descendant of hls) {
      if (descendant === ancestor || descendant.playlistType === "master" || descendant.playlistType === "variant") {
        continue;
      }
      const descendantDir = directoryOf(descendant.url);
      if (descendantDir && descendantDir !== ancestorDir && descendantDir.startsWith(ancestorDir)) {
        removed.add(descendant.url);
      }
    }
  }

  if (removed.size === 0) {
    return items;
  }
  return items.filter((item) => item.kind !== "hls" || !removed.has(item.url));
}

function deriveDefaultTitle(item) {
  const file = fileNameOf(item.url);
  const withoutExtension = file.replace(/\.[a-z0-9]{1,6}$/i, "");
  const cleaned = cleanTitle(withoutExtension);
  if (cleaned && !GENERIC_FILE_NAMES.test(cleaned)) {
    return cleaned;
  }
  const host = hostOf(item.url).replace(/^www\./i, "");
  return host ? `Video from ${host}` : "Video";
}

function mergeCandidates(tab, networkCandidates, scan, siteResolution = null) {
  const items = new Map();
  const order = [];
  const pageTitle = cleanTitle((scan && scan.title) || (tab && tab.title) || "");
  const siteResult = siteResolution && siteResolution.result ? siteResolution.result : null;
  const siteRoom = siteResolution && siteResolution.room ? siteResolution.room : null;
  const resolvedStreams = siteResult && siteResult.status === "resolved"
    ? (Array.isArray(siteResult.streams) && siteResult.streams.length > 0
      ? siteResult.streams
      : siteResult.stream ? [siteResult.stream] : [])
    : [];
  // A resolver-backed room is authoritative, just like ShowMo: only its
  // canonical stream(s) are offered. When the site explicitly says the room is
  // offline/private, unrelated preview streams on the page are hidden instead
  // of being offered as if they belonged to the room. Inconclusive resolver
  // results (not-found/unavailable/error) keep streams captured from the tab
  // as a fallback so a failed lookup never hides a playable stream.
  const suppressGenericCandidates = Boolean(siteResult && [
    "offline", "private",
  ].includes(siteResult.status));
  const authoritativeSite = resolvedStreams.length > 0 || suppressGenericCandidates;

  function addSupported(raw) {
    if (!raw || typeof raw.url !== "string") {
      return null;
    }
    let parsed;
    try {
      parsed = new URL(raw.url);
    } catch {
      return null;
    }
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      return null;
    }

    let url = stripHash(parsed.href);
    let kind = raw.kind;
    if (!["hls", "dash", "file", "auto"].includes(kind)) {
      kind = classifyByUrl(url);
    }
    if (!kind) {
      kind = raw.allowAuto ? "auto" : null;
    }
    if (!kind) {
      return null;
    }
    if (kind === "hls" && raw.from !== "site" && isNoisePlaylistUrl(url)) {
      return null;
    }
    if (kind === "hls") {
      // StripChat's browser player requests low-latency variant playlists or
      // masters without the standard pkey query. Rebuild the canonical
      // standard master from its model id so it still plays after the tab
      // closes (and so variant duplicates collapse into one entry).
      const canonical = canonicalizeStripchatHlsUrl(url);
      if (canonical) {
        url = canonical;
      }
    }

    let item = items.get(url);
    if (!item) {
      item = {
        url,
        kind,
        title: "",
        poster: null,
        durationSeconds: null,
        width: 0,
        height: 0,
        contentType: "",
        sizeBytes: null,
        resourceType: "",
        httpStatus: null,
        initiatorType: "",
        wholeFile: false,
        isLive: false,
        bandwidth: 0,
        name: "",
        siteId: "",
        siteName: "",
        from: [],
        referer: "",
        origin: "",
        userAgent: "",
        authorization: "",
        cookie: "",
        headers: {},
        firstSeen: order.length,
      };
      items.set(url, item);
      order.push(url);
    } else if (item.kind !== "hls" && item.kind !== "dash" && (kind === "hls" || kind === "dash")) {
      item.kind = kind;
    }

    if (raw.from && !item.from.includes(raw.from)) {
      item.from.push(raw.from);
    }

    const title = cleanTitle(raw.title || "");
    if (title && !item.title) {
      item.title = title;
    }
    if (raw.poster && !item.poster) {
      item.poster = raw.poster;
    }
    if (raw.durationSeconds > 0 && !item.durationSeconds) {
      item.durationSeconds = raw.durationSeconds;
    }
    if (raw.width > 0 && !item.width) {
      item.width = raw.width;
    }
    if (raw.height > 0 && !item.height) {
      item.height = raw.height;
    }
    if (raw.bandwidth > 0 && !item.bandwidth) {
      item.bandwidth = raw.bandwidth;
    }
    if (typeof raw.name === "string" && raw.name && !item.name) {
      item.name = raw.name;
    }
    for (const field of [
      "contentType", "sizeBytes", "resourceType", "httpStatus", "initiatorType",
      "referer", "origin", "userAgent", "authorization", "cookie",
    ]) {
      if (raw[field] && !item[field]) {
        item[field] = raw[field];
      }
    }
    if (raw.wholeFile) {
      item.wholeFile = true;
    }
    if (raw.isLive) {
      item.isLive = true;
    }
    if (raw.siteId && !item.siteId) {
      item.siteId = raw.siteId;
    }
    if (raw.siteName && !item.siteName) {
      item.siteName = raw.siteName;
    }
    if (raw.headers && typeof raw.headers === "object") {
      for (const [name, value] of Object.entries(raw.headers)) {
        if (typeof value === "string" && !(name in item.headers)) {
          item.headers[name] = value;
        }
      }
    }
    return item;
  }

  // 0. Canonical stream(s) from the site's own room resolver (ShowMo parity).
  if (resolvedStreams.length > 0) {
    const siteName = siteRoom && siteRoom.siteName ? siteRoom.siteName : "";
    const roomName = siteRoom && siteRoom.name ? siteRoom.name : "";
    for (const stream of resolvedStreams) {
      if (!stream || typeof stream !== "object") {
        continue;
      }
      addSupported({
        url: stream.url,
        kind: stream.kind || "hls",
        from: "site",
        title: stream.title || (siteName && roomName ? `${siteName} - ${roomName}` : siteName),
        poster: stream.poster || null,
        isLive: stream.isLive !== false,
        referer: stream.referer || (siteRoom && siteRoom.url) || "",
        headers: stream.headers || {},
        siteId: siteRoom ? siteRoom.siteId : "",
        siteName,
        width: stream.width,
        height: stream.height,
        bandwidth: stream.bandwidth,
        name: stream.name,
      });
    }
  }

  if (authoritativeSite) {
    const supported = [];
    for (const url of order) {
      const item = items.get(url);
      if (!item) {
        continue;
      }
      if (!item.title) {
        item.title = !isGenericTitle(pageTitle) ? pageTitle : deriveDefaultTitle(item);
      }
      supported.push(item);
    }
    return { supported, unsupported: [], chunkCount: 0, pageTitle };
  }

  // 1. Network candidates observed by the background event page.
  for (const candidate of networkCandidates || []) {
    if (!candidate || typeof candidate.url !== "string") {
      continue;
    }
    addSupported({
      url: candidate.url,
      kind: candidate.kind,
      from: "network",
      contentType: candidate.contentType,
      sizeBytes: candidate.sizeBytes,
      resourceType: candidate.resourceType,
      httpStatus: candidate.httpStatus,
      referer: candidate.referer,
      origin: candidate.origin,
      userAgent: candidate.userAgent,
      authorization: candidate.authorization,
      cookie: candidate.cookie,
      headers: candidate.headers,
    });
  }

  // 2. DOM <video> elements and their fallback sources.
  const unsupported = [];
  const seenUnsupported = new Set();
  let hasBlobOnlyVideo = false;

  if (scan) {
    for (const video of Array.isArray(scan.videos) ? scan.videos : []) {
      if (!video || typeof video !== "object") {
        continue;
      }
      const urls = Array.isArray(video.urls) ? video.urls.filter((u) => typeof u === "string") : [];
      const primary = typeof video.url === "string" ? video.url : "";
      const allUrls = primary && !urls.includes(primary) ? [primary, ...urls] : urls;
      const httpUrls = allUrls.filter(isHttpUrl);
      const videoTitle = cleanTitle(video.title || "");
      const titleForItem = videoTitle || (isGenericTitle(pageTitle) ? "" : pageTitle);
      const poster = isHttpUrl(video.poster) ? video.poster : null;
      const duration = Number.isFinite(video.durationSeconds) && video.durationSeconds > 0
        ? video.durationSeconds
        : null;
      const width = Number.isFinite(video.width) ? video.width : 0;
      const height = Number.isFinite(video.height) ? video.height : 0;

      // Prefer the actually selected source; fall back to HTTP <source> children
      // when the current source is a browser-only blob.
      const playable = isHttpUrl(primary) ? [primary] : httpUrls;
      for (const url of playable) {
        const item = addSupported({
          url,
          kind: classifyByUrl(url),
          from: "page",
          wholeFile: true,
          title: titleForItem,
          poster,
          durationSeconds: duration,
          width,
          height,
          allowAuto: true,
        });
        if (item) {
          // DOM metadata is richer than performance-only entries.
          if (titleForItem && !item.title) {
            item.title = titleForItem;
          }
          if (poster && !item.poster) {
            item.poster = poster;
          }
          if (duration && !item.durationSeconds) {
            item.durationSeconds = duration;
          }
          if (width > 0 && height > 0 && !item.width) {
            item.width = width;
            item.height = height;
          }
        }
      }

      const isBlob = Boolean(video.isBlob) || allUrls.some((url) => /^blob:/i.test(url));

      if (video.hasDrm) {
        const key = `drm|${(videoTitle || "drm").toLowerCase()}`;
        if (!seenUnsupported.has(key)) {
          seenUnsupported.add(key);
          unsupported.push({
            kind: "drm",
            title: videoTitle ? `DRM-protected: ${videoTitle}` : "DRM-protected video",
            detail:
              "This stream is encrypted with Widevine, PlayReady or FairPlay. The keys stay locked inside the browser's DRM module, so SideHos can't decrypt or take it over.",
          });
        }
      } else if (isBlob && playable.length === 0) {
        hasBlobOnlyVideo = true;
      }
    }

    // 3. Resource Timing entries catch manifests loaded before webRequest data
    // was captured (or before the event page restarted).
    for (const resource of Array.isArray(scan.resources) ? scan.resources : []) {
      if (!resource || !isHttpUrl(resource.url)) {
        continue;
      }
      const kind = classifyByUrl(resource.url);
      if (!kind) {
        continue;
      }
      addSupported({
        url: resource.url,
        kind,
        from: "page",
        initiatorType: resource.initiatorType,
        sizeBytes: resource.sizeBytes,
        title: isGenericTitle(pageTitle) ? "" : pageTitle,
      });
    }

    // 4. HLS playlist URLs embedded in the page HTML/JSON. These are probed
    // for #EXTM3U before being shown, like ShowMo's generic extractor.
    for (const playlist of Array.isArray(scan.playlists) ? scan.playlists : []) {
      if (!isHttpUrl(playlist)) {
        continue;
      }
      addSupported({
        url: playlist,
        kind: "hls",
        from: "source",
        title: isGenericTitle(pageTitle) ? "" : pageTitle,
      });
    }
  }

  // Variant pruning happens after playlist probing in enrichHlsCandidates.
  // Chunk/segment files are hidden even when no playlist was captured, so
  // SideHos only ever receives a whole stream.
  const supported = [];
  let chunkCount = 0;
  for (const url of order) {
    const item = items.get(url);
    if (!item) {
      continue;
    }
    if (isChunkFileCandidate(item)) {
      chunkCount += 1;
      continue;
    }
    if (!item.title) {
      item.title = !isGenericTitle(pageTitle) ? pageTitle : deriveDefaultTitle(item);
    }
    supported.push(item);
  }

  const kindRank = { hls: 0, dash: 1, file: 2, auto: 3 };
  supported.sort((a, b) => {
    const rank = kindRank[a.kind] - kindRank[b.kind];
    return rank !== 0 ? rank : a.firstSeen - b.firstSeen;
  });

  if (hasBlobOnlyVideo) {
    unsupported.push({
      kind: "blob",
      title: "Browser-only stream (blob:)",
      detail: supported.length > 0
        ? "This page also builds a video in the browser with MediaSource (blob:), so that player has no network URL of its own. If the HLS or DASH stream above belongs to it, send that instead."
        : "The video is built inside the browser with MediaSource (blob:), so no downloadable network URL is exposed. Start playback and refresh; if only a blob stream exists, SideHos can't take it over.",
    });
  }

  return { supported, unsupported, chunkCount, pageTitle };
}

/* ---------- Building and sending requests ---------- */

async function collectCookies(candidateUrl, cookieStoreId) {
  const jars = [];
  const targets = [candidateUrl];
  try {
    const origin = new URL(candidateUrl).origin + "/";
    if (origin !== candidateUrl) {
      targets.push(origin);
    }
  } catch {
    // Ignore malformed URL; the main target still works.
  }

  for (const url of targets) {
    const details = { url };
    if (typeof cookieStoreId === "string" && cookieStoreId) {
      details.storeId = cookieStoreId;
    }
    try {
      const cookies = await browser.cookies.getAll(details);
      if (Array.isArray(cookies)) {
        jars.push(...cookies);
      }
    } catch {
      // Private browsing or missing permissions for this store; fall back to captured header.
    }
  }

  const seen = new Set();
  const parts = [];
  for (const cookie of jars) {
    const key = `${cookie.storeId || ""}|${cookie.domain || ""}|${cookie.path || ""}|${cookie.name}`;
    if (seen.has(key)) {
      continue;
    }
    seen.add(key);
    parts.push(`${cookie.name}=${cookie.value}`);
  }
  return parts.join("; ");
}

async function buildPayload(item, tab) {
  const pageUrl = (tab && typeof tab.url === "string" && /^https?:/i.test(tab.url)) ? tab.url : undefined;

  let cookies = "";
  try {
    cookies = await collectCookies(item.url, tab ? tab.cookieStoreId : undefined);
  } catch {
    cookies = "";
  }
  if (!cookies && item.cookie) {
    cookies = item.cookie;
  }

  let origin = item.origin || "";
  if (!origin && pageUrl) {
    try {
      origin = new URL(pageUrl).origin;
    } catch {
      origin = "";
    }
  }

  const headers = {};
  let headerCount = 0;
  if (item.headers && typeof item.headers === "object") {
    for (const [name, value] of Object.entries(item.headers)) {
      if (headerCount >= 16 || typeof value !== "string" || !value) {
        continue;
      }
      if (FORBIDDEN_HEADER_NAMES.has(name.toLowerCase())) {
        continue;
      }
      headers[name] = value;
      headerCount += 1;
    }
  }

  const kind = ["hls", "dash", "file"].includes(item.kind) ? item.kind : "auto";

  const payload = {
    url: item.url,
    kind,
    title: item.title || undefined,
    pageUrl: pageUrl || undefined,
    referer: item.referer || pageUrl || undefined,
    origin: origin || undefined,
    userAgent: item.userAgent || navigator.userAgent || undefined,
    cookies: cookies || undefined,
    authorization: item.authorization || undefined,
    poster: item.poster || undefined,
    durationSeconds: item.durationSeconds > 0 ? item.durationSeconds : undefined,
    isLive: Boolean(item.isLive),
    autoplay: true,
  };

  if (headerCount > 0) {
    payload.headers = headers;
  }
  return payload;
}

function eligibleItems() {
  return state.supported.filter((item) => {
    const status = state.statusByUrl.get(item.url);
    return !status || status.status === "rejected";
  });
}

async function addItems(items) {
  if (state.busy || !state.connected || !state.baseUrl || !items || items.length === 0) {
    return;
  }

  state.busy = true;
  state.notice = null;
  render();

  let added = 0;
  let duplicates = 0;
  let rejected = 0;
  let firstError = "";
  let networkError = "";

  try {
    for (let offset = 0; offset < items.length; offset += MAX_BATCH) {
      const chunk = items.slice(offset, offset + MAX_BATCH);
      const payloadVideos = [];
      for (const item of chunk) {
        payloadVideos.push(await buildPayload(item, state.tab));
      }

      let response;
      try {
        response = await fetch(`${state.baseUrl}/api/videos`, {
          method: "POST",
          cache: "no-store",
          headers: {
            "Content-Type": "application/json",
            Accept: "application/json",
          },
          body: JSON.stringify({ videos: payloadVideos }),
        });
      } catch {
        networkError = "Couldn't reach SideHos. Is the desktop app still running?";
        break;
      }

      let data = null;
      try {
        data = await response.json();
      } catch {
        data = null;
      }

      if (!response.ok) {
        networkError = data && typeof data.error === "string"
          ? data.error
          : `SideHos returned HTTP ${response.status}.`;
        break;
      }

      const results = data && Array.isArray(data.results) ? data.results : [];
      for (let index = 0; index < chunk.length; index += 1) {
        const item = chunk[index];
        let result = results[index];
        if (!result || typeof result !== "object") {
          result = results.find((entry) => entry && stripHash(entry.url) === item.url);
        }
        if (!result) {
          continue;
        }

        const status = result.status;
        if (status === "added") {
          added += 1;
        } else if (status === "duplicate") {
          duplicates += 1;
        } else {
          rejected += 1;
          if (!firstError) {
            firstError = typeof result.error === "string" && result.error
              ? result.error
              : "This video was rejected.";
          }
        }

        state.statusByUrl.set(item.url, {
          status,
          id: typeof result.id === "string" ? result.id : "",
          error: typeof result.error === "string" ? result.error : "",
        });
      }
    }
  } finally {
    state.busy = false;
  }

  if (networkError) {
    const server = await discoverServer();
    if (!server) {
      state.connected = false;
      state.baseUrl = "";
      state.port = 0;
    }
    state.notice = { kind: "error", text: networkError };
  } else if (rejected > 0) {
    const parts = [];
    if (added > 0) {
      parts.push(`${added} added`);
    }
    if (duplicates > 0) {
      parts.push(`${duplicates} already in SideHos`);
    }
    parts.push(`${rejected} rejected`);
    let text = `${parts.join(", ")}.`;
    if (firstError) {
      text += ` ${firstError}`;
    }
    if (added > 0) {
      text += " You can close this tab.";
    }
    state.notice = { kind: added > 0 ? "warning" : "error", text };
  } else if (added > 0) {
    const text = duplicates > 0
      ? `${added} added to SideHos, ${duplicates} already there. You can close this tab.`
      : `${added} added to SideHos. You can close this tab.`;
    state.notice = { kind: "success", text };
  } else if (duplicates > 0) {
    state.notice = { kind: "success", text: "Already in SideHos. Nothing new was added." };
  }

  render();
}

async function addAll() {
  await addItems(eligibleItems());
}

/* ---------- Rendering ---------- */

function kindLabel(item) {
  if (item.kind === "hls") {
    return "HLS";
  }
  if (item.kind === "dash") {
    return "DASH";
  }
  const ext = extensionOf(item.url).replace(/^\./, "").toUpperCase();
  return ext.length >= 1 && ext.length <= 5 ? ext : "VIDEO";
}

function renderVideoCard(item) {
  const card = el("article", "video-card");
  const top = el("div", "card-top");
  const badge = el("span", `badge ${item.kind === "hls" || item.kind === "dash" ? "accent" : "neutral"}`, kindLabel(item));
  const main = el("div", "card-main");
  const title = el("div", "card-title", item.title);
  title.title = item.url;
  main.append(title);

  const meta = el("div", "card-meta");
  const host = hostOf(item.url);
  if (host) {
    const hostNode = el("span", "meta-host", host);
    hostNode.title = item.url;
    meta.append(hostNode);
  }
  const file = fileNameOf(item.url);
  if (file) {
    const fileNode = el("span", "meta-file", truncated(file, 36));
    fileNode.title = file;
    meta.append(fileNode);
  }
  const duration = formatDuration(item.durationSeconds);
  if (duration) {
    meta.append(el("span", "meta-tag", duration));
  }
  if (item.isLive) {
    const live = el("span", "meta-tag live", "LIVE");
    live.title = "Live playlist with no #EXT-X-ENDLIST";
    meta.append(live);
  }
  if (item.width > 0 && item.height > 0) {
    meta.append(el("span", "meta-tag", `${item.width}×${item.height}`));
  } else if (item.resolutionLabel) {
    meta.append(el("span", "meta-tag", item.resolutionLabel));
  }
  const size = formatBytes(item.sizeBytes);
  if (size) {
    meta.append(el("span", "meta-tag", size));
  }
  if (item.from.includes("site")) {
    const tag = el("span", "meta-tag", item.siteName ? `resolved by ${item.siteName}` : "resolved by site");
    tag.title = "Resolved from the site's own room data instead of guessing from page traffic";
    meta.append(tag);
  } else if (item.from.length === 1 && (item.from[0] === "page" || item.from[0] === "source")) {
    const fromSource = item.from[0] === "source";
    const tag = el("span", "meta-tag", fromSource ? "from page source" : "from page");
    tag.title = fromSource
      ? "HLS playlist found in the page source and verified as #EXTM3U"
      : "Found in the page DOM or Resource Timing buffer";
    meta.append(tag);
  }
  main.append(meta);
  top.append(badge, main);

  const status = state.statusByUrl.get(item.url);
  if (status && status.status === "added") {
    top.append(el("span", "chip success", "Added"));
  } else if (status && status.status === "duplicate") {
    top.append(el("span", "chip accent", "In SideHos"));
  } else {
    const button = el("button", "btn secondary small add-btn", status && status.status === "rejected" ? "Retry" : "Add");
    button.type = "button";
    button.disabled = state.busy;
    button.addEventListener("click", () => {
      void addItems([item]);
    });
    top.append(button);
  }

  card.append(top);

  if (status && status.status === "rejected" && status.error) {
    card.append(el("div", "card-error", status.error));
  }

  return card;
}

function renderPlaceholder(title, detail) {
  const card = el("div", "placeholder-card");
  if (title) {
    card.append(el("strong", "", title));
  }
  if (detail) {
    card.append(document.createTextNode(detail));
  }
  return card;
}

function renderUnsupportedCard(entry) {
  const card = el("article", "unsupported-card");
  const title = el("div", "unsupported-title");
  title.append(warningIcon(), document.createTextNode(entry.title));
  card.append(title, el("div", "unsupported-detail", entry.detail));
  return card;
}

function render() {
  if (!els.refreshBtn) {
    return;
  }

  const pageTitle = state.tab && state.tab.title
    ? cleanTitle(state.tab.title)
    : "Current tab";
  els.pageTitle.textContent = truncated(pageTitle || "Current tab", 46);
  els.pageTitle.title = pageTitle;

  els.connectionDot.classList.toggle("online", state.connected);
  els.connectionDot.classList.toggle("offline", !state.connected);

  if (state.connected) {
    els.connectionText.textContent = state.version ? `SideHos ${state.version} ready` : "SideHos ready";
    els.connectionDetail.textContent = `127.0.0.1:${state.port}`;
  } else {
    els.connectionText.textContent = state.loading ? "Checking SideHos…" : "SideHos not running";
    els.connectionDetail.textContent = state.loading ? "" : "Start the desktop app";
  }

  els.disconnectedState.hidden = state.connected || state.loading;
  els.connectedContent.hidden = !state.connected;

  els.refreshBtn.disabled = state.loading || state.busy;

  if (!state.connected) {
    return;
  }

  const siteMessage = siteResolutionMessage(state.siteResolution);

  // Toolbar summary and Add all button.
  if (state.loading) {
    els.summaryText.textContent = "Looking for videos…";
  } else if (state.supported.length === 0) {
    els.summaryText.textContent = siteMessage
      ? siteMessage.summary
      : state.chunkCount > 0
        ? "Only stream fragments found"
        : "No transferable video found";
  } else {
    const liveCount = state.supported.filter((item) => item.isLive).length;
    if (liveCount === state.supported.length) {
      els.summaryText.textContent = `${liveCount} live stream${liveCount === 1 ? "" : "s"} found on this page`;
    } else {
      els.summaryText.textContent = `${state.supported.length} video${state.supported.length === 1 ? "" : "s"} found on this page`;
    }
  }

  const eligible = eligibleItems();
  els.addAllBtn.hidden = state.supported.length === 0;
  els.addAllBtn.disabled = state.busy || state.loading || eligible.length === 0;
  els.addAllBtn.textContent = state.busy
    ? "Adding…"
    : eligible.length > 1
      ? `Add all (${eligible.length})`
      : "Add all";

  // Notice banner.
  if (state.notice && state.notice.text) {
    els.noticeBox.hidden = false;
    els.noticeBox.className = `notice ${state.notice.kind}`;
    els.noticeBox.textContent = state.notice.text;
  } else {
    els.noticeBox.hidden = true;
    els.noticeBox.textContent = "";
  }

  // Supported videos.
  els.videoList.replaceChildren();
  if (state.loading && state.supported.length === 0) {
    els.videoList.append(renderPlaceholder("Scanning this page…", "Looking at network requests, video elements and loaded resources."));
  } else if (state.supported.length === 0) {
    const restricted = !state.tab || !state.tab.url || !/^(https?|file):/i.test(state.tab.url);
    if (siteMessage) {
      els.videoList.append(renderPlaceholder(siteMessage.title, siteMessage.detail));
    } else if (restricted) {
      els.videoList.append(renderPlaceholder(
        "This page can't be inspected",
        "Firefox doesn't let extensions scan browser or add-on pages. Open a regular website tab with a video and press refresh.",
      ));
    } else if (state.chunkCount > 0) {
      els.videoList.append(renderPlaceholder(
        "Only stream fragments found",
        "This page loaded video chunks (segments), not a complete HLS/DASH playlist or full video file. Start playback, then press refresh; SideHos only takes whole streams.",
      ));
    } else {
      els.videoList.append(renderPlaceholder(
        "No video stream found yet",
        "Start playing the video in this tab, then press refresh. Adaptive streams only show up after the page requests them.",
      ));
    }
  } else {
    for (const item of state.supported) {
      els.videoList.append(renderVideoCard(item));
    }
  }

  // Unsupported (DRM / browser-only) videos.
  els.unsupportedList.replaceChildren();
  els.unsupportedSection.hidden = state.unsupported.length === 0;
  for (const entry of state.unsupported) {
    els.unsupportedList.append(renderUnsupportedCard(entry));
  }
}

/* ---------- Full refresh flow ---------- */

async function refreshAll(showLoading) {
  if (state.busy) {
    return;
  }

  state.notice = null;
  state.siteResolution = null;
  if (showLoading) {
    state.loading = true;
  }
  els.refreshBtn.disabled = true;
  els.refreshBtn.classList.add("spinning");
  render();

  try {
    const tabs = await browser.tabs.query({ active: true, currentWindow: true });
    state.tab = tabs && tabs[0] ? tabs[0] : null;

    if (!state.tab || state.tab.id == null) {
      state.connected = false;
      state.baseUrl = "";
      state.port = 0;
      state.supported = [];
      state.unsupported = [];
      state.chunkCount = 0;
      state.siteResolution = null;
      return;
    }

    const server = await discoverServer();
    if (!server) {
      state.connected = false;
      state.baseUrl = "";
      state.port = 0;
      state.supported = [];
      state.unsupported = [];
      state.chunkCount = 0;
      state.siteResolution = null;
      state.statusByUrl = new Map();
      return;
    }

    state.connected = true;
    state.baseUrl = server.baseUrl;
    state.port = server.port;
    state.version = server.version;

    const [queue, networkCandidates, scan] = await Promise.all([
      loadExistingQueue().catch(() => []),
      fetchNetworkCandidates(state.tab),
      scanPage(state.tab),
    ]);

    const statusByUrl = new Map();
    for (const entry of queue) {
      if (entry && typeof entry.url === "string" && entry.url) {
        statusByUrl.set(stripHash(entry.url), {
          status: "added",
          id: typeof entry.id === "string" ? entry.id : "",
          error: "",
        });
      }
    }
    state.statusByUrl = statusByUrl;

    // Supported live-cam sites get the same dedicated room resolvers ShowMo
    // uses, rather than treating every preview loop on the page as a stream.
    state.siteResolution = await resolveSiteStream(state.tab, scan, networkCandidates);

    const merged = mergeCandidates(state.tab, networkCandidates, scan, state.siteResolution);
    state.supported = await enrichHlsCandidates(merged.supported);
    state.unsupported = merged.unsupported;
    state.chunkCount = merged.chunkCount || 0;
    state.pageTitle = merged.pageTitle;

    const siteStatus = state.siteResolution && state.siteResolution.result
      ? state.siteResolution.result.status
      : "";
    if (["error", "not-found", "unavailable"].includes(siteStatus) && merged.supported.length > 0) {
      const siteName = state.siteResolution.room && state.siteResolution.room.siteName
        ? state.siteResolution.room.siteName
        : "Site";
      const detail = state.siteResolution.result.detail || "Unknown error.";
      state.notice = {
        kind: "warning",
        text: siteStatus === "error"
          ? `${siteName} lookup failed: ${detail} Showing streams detected on this page instead.`
          : `${siteName} couldn't confirm this room's stream. Showing streams detected on this page instead.`,
      };
    }

    // Re-apply "Added" state now that the list exists (kept in the map above).
    for (const item of state.supported) {
      if (!state.statusByUrl.has(item.url) && queue.some((entry) => entry && typeof entry.url === "string" && stripHash(entry.url) === item.url)) {
        state.statusByUrl.set(item.url, { status: "added", id: "", error: "" });
      }
    }
  } catch (error) {
    state.chunkCount = 0;
    state.notice = {
      kind: "error",
      text: `Couldn't scan this page. ${error && error.message ? error.message : "Unknown error."}`,
    };
  } finally {
    state.loading = false;
    els.refreshBtn.classList.remove("spinning");
    els.refreshBtn.disabled = false;
    render();
  }
}
