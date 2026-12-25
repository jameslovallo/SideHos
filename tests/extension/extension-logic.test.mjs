import fs from "node:fs";
import vm from "node:vm";
import assert from "node:assert/strict";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const extensionDir = path.resolve(here, "..", "..", "extension");
const popupSource = fs.readFileSync(path.join(extensionDir, "popup.js"), "utf8");
const contentSource = fs.readFileSync(path.join(extensionDir, "content.js"), "utf8");
const backgroundSource = fs.readFileSync(path.join(extensionDir, "background.js"), "utf8");

/* ---------------- popup tests ---------------- */

const calls = [];
const masterText = `#EXTM3U
#EXT-X-VERSION:3
#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360
360p/index.m3u8
#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720
720p/index.m3u8
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",URI="audio/en.m3u8"
`;
const liveMediaText = `#EXTM3U
#EXT-X-VERSION:7
#EXT-X-TARGETDURATION:4
#EXT-X-MEDIA-SEQUENCE:10
#EXT-X-MAP:URI="init.mp4"
#EXTINF:4.0,
https://seg.example.net/chunks/1001.mp4
#EXTINF:4.0,
https://seg.example.net/chunks/1002.mp4
#EXTINF:4.0,
https://seg.example.net/chunks/opaque.mp4
`;
const mediaText = `#EXTM3U
#EXT-X-TARGETDURATION:6
#EXTINF:6.0,
https://media.example.com/live/seg-0001.mp4
#EXT-X-ENDLIST
`;
const siteMasterText = `#EXTM3U
#EXT-X-STREAM-INF:BANDWIDTH=1200000
variant/index.m3u8
`;
const siteVariantText = `#EXTM3U
#EXT-X-TARGETDURATION:6
#EXTINF:6.0,
seg-1.mp4
`;

const routes = new Map([
  ["https://cdn.example.com/live/master.m3u8", { text: masterText }],
  ["https://cdn.example.com/live/720p/index.m3u8", { text: liveMediaText }],
  ["https://media.example.com/live.m3u8", { text: mediaText }],
  ["https://site.example/assets/live.m3u8", { text: siteMasterText }],
  ["https://site.example/assets/variant/index.m3u8", { text: siteVariantText }],
  ["https://site.example/assets/not-real.m3u8", { text: "<!doctype html><html>not a playlist</html>", contentType: "text/html" }],
]);

const popupContext = vm.createContext({
  console,
  URL,
  AbortController,
  setTimeout,
  clearTimeout,
  Response,
  Headers,
  document: { addEventListener() {} },
  navigator: { userAgent: "test" },
  fetch: async (input, init) => {
    const url = typeof input === "string" ? input : input.url;
    calls.push({ url, init });
    const route = routes.get(url);
    if (!route) {
      throw new Error(`No fetch stub for ${url}`);
    }
    return new Response(route.text, {
      status: 200,
      headers: { "content-type": route.contentType || "application/vnd.apple.mpegurl" },
    });
  },
});
vm.runInContext(
  popupSource + "\n;globalThis.__test = { parseHlsPlaylist, enrichHlsCandidates, mergeCandidates, classifyByUrl, isChunkFileCandidate, hasWholeFileEvidence };",
  popupContext,
  { filename: "popup.js" },
);
const popup = popupContext.__test;

// parseHlsPlaylist: master + live media.
const parsedMaster = popup.parseHlsPlaylist(masterText, "https://cdn.example.com/live/master.m3u8");
assert.equal(parsedMaster.isMaster, true);
assert.equal(parsedMaster.isMedia, false);
assert.ok(parsedMaster.variants.includes("https://cdn.example.com/live/360p/index.m3u8"));
assert.ok(parsedMaster.variants.includes("https://cdn.example.com/live/720p/index.m3u8"));
assert.ok(parsedMaster.variants.includes("https://cdn.example.com/live/audio/en.m3u8"));
assert.deepEqual([...parsedMaster.streamVariants], [
  "https://cdn.example.com/live/360p/index.m3u8",
  "https://cdn.example.com/live/720p/index.m3u8",
]);

const parsedLive = popup.parseHlsPlaylist(liveMediaText, "https://cdn.example.com/live/720p/index.m3u8");
assert.equal(parsedLive.isMaster, false);
assert.equal(parsedLive.isMedia, true);
assert.equal(parsedLive.isLive, true);
assert.ok(parsedLive.segments.includes("https://seg.example.net/chunks/1001.mp4"));
assert.ok(parsedLive.segments.includes("https://seg.example.net/chunks/opaque.mp4"));
assert.ok(parsedLive.segments.includes("https://cdn.example.com/live/720p/init.mp4"));

const parsedVod = popup.parseHlsPlaylist(mediaText, "https://media.example.com/live.m3u8");
assert.equal(parsedVod.isMedia, true);
assert.equal(parsedVod.isLive, false);
assert.ok(parsedVod.segments.includes("https://media.example.com/live/seg-0001.mp4"));
assert.equal(popup.parseHlsPlaylist("<html>nope</html>", "https://x/"), null);

// merge + enrich.
const tab = { id: 1, title: "Live show", url: "https://example.com/watch" };
const mediaNetwork = (url, sizeBytes, overrides = {}) => ({
  url,
  kind: "file",
  contentType: "video/mp4",
  sizeBytes,
  resourceType: "xmlhttprequest",
  httpStatus: 200,
  from: "network",
  ...overrides,
});
const networkCandidates = [
  { url: "https://cdn.example.com/live/master.m3u8", kind: "hls", contentType: "application/vnd.apple.mpegurl", sizeBytes: 900, resourceType: "xmlhttprequest", httpStatus: 200, from: "network" },
  { url: "https://cdn.example.com/live/720p/index.m3u8", kind: "hls", contentType: "application/vnd.apple.mpegurl", sizeBytes: 900, resourceType: "xmlhttprequest", httpStatus: 200, from: "network" },
  { url: "https://media.example.com/live.m3u8", kind: "hls", contentType: "application/vnd.apple.mpegurl", sizeBytes: 400, resourceType: "xmlhttprequest", httpStatus: 200, from: "network" },
  // Segment-style names and small script-fetched media are chunks.
  mediaNetwork("https://seg.example.net/chunks/1001.mp4", 500000),
  mediaNetwork("https://seg.example.net/chunks/9999.mp4", 500000),
  mediaNetwork("https://seg.example.net/chunks/opaque.mp4", 30 * 1024 * 1024),
  mediaNetwork("https://cdn.example.com/live/promo.mp4", 1048576),
  mediaNetwork("https://seg.example.net/chunks/opaque-random.mp4", 800000),
  // Whole-file evidence (media load / DOM) keeps direct videos, even when
  // short or numerically named.
  mediaNetwork("https://files.example.org/videos/movie.mp4", 250 * 1024 * 1024, { resourceType: "media" }),
  mediaNetwork("https://other.example.org/12345.mp4", 500000, { resourceType: "media" }),
  mediaNetwork("https://media.example.com/live/seg-0002.mp4", 700000),
  mediaNetwork("https://site.example/assets/seg-1.mp4", 300000),
];
const scan = {
  title: "Live show",
  videos: [],
  resources: [],
  playlists: [
    "https://site.example/assets/live.m3u8",
    "https://site.example/assets/not-real.m3u8",
    "https://site.example/assets/missing.m3u8",
  ],
};

const merged = popup.mergeCandidates(tab, networkCandidates, scan);
const enriched = await popup.enrichHlsCandidates(merged.supported);
const urls = enriched.map((item) => item.url);
console.log("Enriched URLs:", urls);

assert.ok(urls.includes("https://cdn.example.com/live/master.m3u8"), "master kept");
assert.ok(urls.includes("https://media.example.com/live.m3u8"), "media playlist kept");
assert.ok(urls.includes("https://site.example/assets/live.m3u8"), "page-source master kept");
assert.ok(urls.includes("https://files.example.org/videos/movie.mp4"), "unrelated large mp4 kept");
assert.ok(urls.includes("https://other.example.org/12345.mp4"), "whole-file-evidence numeric mp4 kept");
assert.equal(merged.chunkCount, 6, "segment-named and small script-fetched files counted as chunks");
assert.ok(!urls.includes("https://cdn.example.com/live/720p/index.m3u8"), "variant pruned");
assert.ok(!urls.includes("https://seg.example.net/chunks/1001.mp4"), "exact segment pruned");
assert.ok(!urls.includes("https://seg.example.net/chunks/9999.mp4"), "same-dir segment pruned");
assert.ok(!urls.includes("https://seg.example.net/chunks/opaque.mp4"), "large opaque segment pruned via playlist segment list");
assert.ok(!urls.includes("https://seg.example.net/chunks/opaque-random.mp4"), "opaque script-fetched chunk pruned even without playlist reference");
assert.ok(!urls.includes("https://cdn.example.com/live/promo.mp4"), "small file under playlist dir pruned");
assert.ok(!urls.includes("https://media.example.com/live/seg-0002.mp4"), "segment-named file on playlist host pruned");
assert.ok(!urls.includes("https://site.example/assets/seg-1.mp4"), "segment found via variant probe pruned");
assert.ok(!urls.includes("https://site.example/assets/not-real.m3u8"), "unverified page-source playlist dropped");
assert.ok(!urls.includes("https://site.example/assets/missing.m3u8"), "unreachable page-source playlist dropped");

const byUrl = new Map(enriched.map((item) => [item.url, item]));
assert.equal(byUrl.get("https://cdn.example.com/live/master.m3u8").playlistType, "master");
assert.equal(byUrl.get("https://cdn.example.com/live/master.m3u8").isLive, true, "live propagates from variant");
assert.equal(byUrl.get("https://media.example.com/live.m3u8").playlistType, "media");
assert.equal(byUrl.get("https://media.example.com/live.m3u8").isLive, false);
assert.equal(byUrl.get("https://site.example/assets/live.m3u8").playlistType, "master");
assert.equal(byUrl.get("https://site.example/assets/live.m3u8").isLive, true, "live found via variant probe");
assert.equal(byUrl.get("https://site.example/assets/live.m3u8").from.includes("source"), true);

// First item should be a master HLS playlist.
assert.equal(enriched[0].kind, "hls");
assert.equal(enriched[0].playlistType, "master");

// Probe credentials include cookies.
assert.ok(calls.some((call) => call.url === "https://cdn.example.com/live/master.m3u8" && call.init.credentials === "include"));
const probeCount = calls.filter((c) => c.url === "https://cdn.example.com/live/master.m3u8").length;
assert.equal(probeCount, 1, "each playlist probed once");
assert.ok(calls.some((c) => c.url === "https://site.example/assets/variant/index.m3u8"), "variant probed for master-only metadata");

// A page where only chunks/segments were captured exposes no stream at all
// and reports how many fragment candidates were hidden.
const chunkOnly = popup.mergeCandidates(
  { id: 2, title: "Live", url: "https://example.com/live" },
  [
    mediaNetwork("https://live.example.com/seg-0001.mp4", 900000),
    mediaNetwork("https://live.example.com/opaque?id=7", 900000),
    mediaNetwork("https://live.example.com/opaque?id=8", 900000, { contentType: "video/iso.segment" }),
    mediaNetwork("https://live.example.com/random.mp4", null, { httpStatus: 206 }),
  ],
  null,
);
assert.deepEqual([...chunkOnly.supported], [], "chunks are never presented as videos");
assert.equal(chunkOnly.chunkCount, 4);

// Whole direct files stay; small/unknown-size script fetches are fragments.
const directFiles = popup.mergeCandidates(
  { id: 3, title: "Direct", url: "https://example.com/direct" },
  [
    mediaNetwork("https://v.example.com/video.mp4", 2_000_000, { resourceType: "media" }),
    mediaNetwork("https://v.example.com/small-fetch.mp4", 2_000_000),
    mediaNetwork("https://v.example.com/large-fetch.mp4", 50 * 1024 * 1024),
    mediaNetwork("https://v.example.com/12345.mp4", 500_000, { resourceType: "media", httpStatus: 206 }),
    mediaNetwork("https://v.example.com/range-script.mp4", null, { httpStatus: 206 }),
  ],
  null,
);
const directUrls = directFiles.supported.map((item) => item.url);
assert.ok(directUrls.includes("https://v.example.com/video.mp4"), "direct media load kept");
assert.ok(directUrls.includes("https://v.example.com/large-fetch.mp4"), "large script-fetched file kept");
assert.ok(directUrls.includes("https://v.example.com/12345.mp4"), "numeric file with media evidence kept");
assert.ok(!directUrls.includes("https://v.example.com/small-fetch.mp4"), "small script-fetched file hidden");
assert.ok(!directUrls.includes("https://v.example.com/range-script.mp4"), "script-fetched 206 fragment hidden");
assert.equal(directFiles.chunkCount, 2);

// DOM <video> sources and Resource Timing media loads are whole-file evidence;
// fetch/beacon/resource entries without it are chunks.
const domAndResources = popup.mergeCandidates(
  { id: 4, title: "Page", url: "https://example.com/page" },
  [
    mediaNetwork("https://v.example.com/from-xhr-but-in-dom.mp4", 1_000_000),
    mediaNetwork("https://v.example.com/only-xhr.mp4", 1_000_000),
  ],
  {
    title: "Page",
    playlists: [],
    videos: [{
      url: "https://v.example.com/from-xhr-but-in-dom.mp4",
      urls: ["https://v.example.com/from-xhr-but-in-dom.mp4"],
      title: "Clip",
      durationSeconds: 42,
    }],
    resources: [
      { url: "https://v.example.com/direct-tiny.mp4", initiatorType: "video", sizeBytes: 1500000 },
      { url: "https://v.example.com/fetched-tiny.mp4", initiatorType: "fetch", sizeBytes: 1500000 },
      { url: "https://v.example.com/beacon-tiny.mp4", initiatorType: "beacon", sizeBytes: 1500000 },
    ],
  },
);
const domUrls = domAndResources.supported.map((item) => item.url);
assert.ok(domUrls.includes("https://v.example.com/from-xhr-but-in-dom.mp4"), "DOM source overrides network chunk classification");
assert.ok(domUrls.includes("https://v.example.com/direct-tiny.mp4"), "video Resource Timing entry kept");
assert.ok(!domUrls.includes("https://v.example.com/only-xhr.mp4"), "unbacked XHR file hidden");
assert.ok(!domUrls.includes("https://v.example.com/fetched-tiny.mp4"), "fetch Resource Timing segment hidden");
assert.ok(!domUrls.includes("https://v.example.com/beacon-tiny.mp4"), "beacon Resource Timing segment hidden");
assert.equal(domAndResources.chunkCount, 3);
const domItem = domAndResources.supported.find((item) => item.url === "https://v.example.com/from-xhr-but-in-dom.mp4");
assert.equal(domItem.title, "Clip");
assert.equal(domItem.durationSeconds, 42);

// A DOM <video> with a segment-looking/numeric filename is still a whole file.
const domNumeric = popup.mergeCandidates(
  { id: 5, title: "Numeric", url: "https://example.com/numeric" },
  [],
  {
    title: "Numeric",
    playlists: [],
    videos: [{ url: "https://v.example.com/12345.mp4", urls: ["https://v.example.com/12345.mp4"], title: "Numeric clip" }],
    resources: [],
  },
);
assert.deepEqual([...domNumeric.supported.map((item) => item.url)], ["https://v.example.com/12345.mp4"]);
assert.equal(domNumeric.chunkCount, 0);

// A real direct file is kept even when it sits in a playlist directory and is
// small; only non-media/unevidenced files there are hidden as segments.
const mixed = popup.mergeCandidates(
  { id: 6, title: "Mixed", url: "https://example.com/watch" },
  [
    { url: "https://cdn.example.com/live/master.m3u8", kind: "hls", contentType: "application/vnd.apple.mpegurl", sizeBytes: 900, resourceType: "xmlhttprequest", httpStatus: 200, from: "network" },
    mediaNetwork("https://cdn.example.com/live/trailer.mp4", 900_000, { resourceType: "media" }),
  ],
  null,
);
const mixedEnriched = await popup.enrichHlsCandidates(mixed.supported);
const mixedUrls = mixedEnriched.map((item) => item.url);
assert.ok(mixedUrls.includes("https://cdn.example.com/live/master.m3u8"));
assert.ok(mixedUrls.includes("https://cdn.example.com/live/trailer.mp4"), "whole direct file beside a playlist kept");

/* ---------------- content.js tests ---------------- */

let listener = null;
const html = String.raw`<html><body><video></video><script>window.__STATE__ = {"hls":"https:\/\/cdn.example.com\/live\/master.m3u8?token=abc&amp;x=1","rel":"\/streams\/live.m3u8","rel2":"/other/live.m3u8","escaped":"https://cdn2.example.com\u002Flive\u002Fplay.m3u8","proto":"\/\/cdn3.example.com\/live\/x.m3u8"};</script></body></html>`;
const contentContext = vm.createContext({
  console,
  URL,
  Promise,
  document: {
    documentElement: { innerHTML: html },
    title: "Live page",
    querySelectorAll: () => [],
  },
  location: { href: "https://example.com/watch/1" },
  performance: { getEntriesByType: () => [] },
  browser: { runtime: { onMessage: { addListener: (fn) => { listener = fn; } } } },
});
vm.runInContext(contentSource, contentContext, { filename: "content.js" });
const scanResult = await listener({ type: "sidehos:scan" });
console.log("Page playlists:", scanResult.playlists);
assert.ok(scanResult.playlists.includes("https://cdn.example.com/live/master.m3u8?token=abc&x=1"));
assert.ok(scanResult.playlists.includes("https://example.com/streams/live.m3u8"));
assert.ok(scanResult.playlists.includes("https://example.com/other/live.m3u8"));
assert.ok(scanResult.playlists.includes("https://cdn2.example.com/live/play.m3u8"));
assert.ok(scanResult.playlists.includes("https://cdn3.example.com/live/x.m3u8"));

/* ---------------- background.js tests ---------------- */

const noop = { addListener() {} };
const backgroundContext = vm.createContext({
  console,
  URL,
  // Pending-request expiry timers are not under test; avoid keeping Node alive.
  setTimeout: () => 0,
  clearTimeout: () => {},
  browser: {
    storage: { session: { get: async () => ({}), set: async () => {}, remove: async () => {} } },
    runtime: { onMessage: noop },
    webRequest: {
      onBeforeRequest: noop,
      onBeforeSendHeaders: noop,
      onHeadersReceived: noop,
      onCompleted: noop,
      onErrorOccurred: noop,
    },
    tabs: { onRemoved: noop },
  },
});
vm.runInContext(
  backgroundSource + "\n;globalThis.__test = { classifyCandidate, onBeforeSendHeaders, onHeadersReceived, getCandidatesForTab };",
  backgroundContext,
  { filename: "background.js" },
);
const bg = backgroundContext.__test;
const classifyCases = [
  ["https://cdn.example.com/live/seg-123.mp4", "video/mp4", null],
  ["https://cdn.example.com/live/init.mp4", "video/mp4", null],
  ["https://cdn.example.com/live/init-stream0.mp4", "video/mp4", null],
  ["https://cdn.example.com/live/chunk-stream0-00001.mp4", "video/mp4", null],
  ["https://cdn.example.com/live/fileSequence12345.mp4", "video/mp4", null],
  ["https://cdn.example.com/live/segment_1.ts", "video/mp2t", null],
  ["https://cdn.example.com/live/index.ts", "video/mp2t", null],
  ["https://cdn.example.com/live/video.mp4", "video/mp4", "file"],
  ["https://cdn.example.com/live/movie.mp4", "video/mp4", "file"],
  ["https://cdn.example.com/live/master.m3u8", "text/plain", "hls"],
  ["https://cdn.example.com/live/stream.m3u8", "application/vnd.apple.mpegurl", "hls"],
  ["https://cdn.example.com/live/playlist?token=1", "application/x-mpegurl", "hls"],
  ["https://cdn.example.com/live/manifest.mpd", "application/dash+xml", "dash"],
  ["https://cdn.example.com/live/blob", "application/octet-stream", null],
];
for (const [url, ct, expected] of classifyCases) {
  assert.equal(bg.classifyCandidate(url, ct), expected, `${url} (${ct})`);
}

// Capture path: background stores load type/status/size, and the popup keeps
// the media-element movie while filtering the opaque XHR fragment.
const requestHeaders = [
  { name: "Referer", value: "https://example.com/watch" },
  { name: "User-Agent", value: "TestBrowser/1.0" },
];
bg.onBeforeSendHeaders({
  requestId: "req-movie",
  tabId: 10,
  url: "https://cdn.example.com/media/movie.mp4",
  method: "GET",
  type: "media",
  requestHeaders,
});
bg.onHeadersReceived({
  requestId: "req-movie",
  tabId: 10,
  url: "https://cdn.example.com/media/movie.mp4",
  statusCode: 200,
  type: "media",
  responseHeaders: [
    { name: "Content-Type", value: "video/mp4" },
    { name: "Content-Length", value: "1048576" },
  ],
});
bg.onBeforeSendHeaders({
  requestId: "req-fragment",
  tabId: 10,
  url: "https://cdn.example.com/media/opaque?id=9",
  method: "GET",
  type: "xmlhttprequest",
  requestHeaders,
});
bg.onHeadersReceived({
  requestId: "req-fragment",
  tabId: 10,
  url: "https://cdn.example.com/media/opaque?id=9",
  statusCode: 200,
  type: "xmlhttprequest",
  responseHeaders: [
    { name: "Content-Type", value: "video/mp4" },
    { name: "Content-Length", value: "2000000" },
  ],
});
const captured = await bg.getCandidatesForTab(10, "https://example.com/watch");
assert.equal(captured.candidates.length, 2);
const movieCandidate = captured.candidates.find((item) => item.url.endsWith("/movie.mp4"));
assert.equal(movieCandidate.kind, "file");
assert.equal(movieCandidate.resourceType, "media");
assert.equal(movieCandidate.httpStatus, 200);
assert.equal(movieCandidate.sizeBytes, 1048576);
assert.equal(movieCandidate.referer, "https://example.com/watch");
assert.equal(movieCandidate.userAgent, "TestBrowser/1.0");
const fragmentCandidate = captured.candidates.find((item) => item.url.includes("opaque"));
assert.equal(fragmentCandidate.resourceType, "xmlhttprequest");
assert.equal(fragmentCandidate.httpStatus, 200);

const capturedMerged = popup.mergeCandidates(
  { id: 10, title: "Movie page", url: "https://example.com/watch" },
  captured.candidates,
  null,
);
assert.deepEqual([...capturedMerged.supported.map((item) => item.url)], ["https://cdn.example.com/media/movie.mp4"]);
assert.equal(capturedMerged.chunkCount, 1);

console.log("ALL EXTENSION LOGIC TESTS PASSED");
