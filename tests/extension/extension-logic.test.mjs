import fs from "node:fs";
import vm from "node:vm";
import assert from "node:assert/strict";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const extensionDir = path.resolve(here, "..", "..", "extension");
const senderSource = fs.readFileSync(path.join(extensionDir, "sender.js"), "utf8");
const popupSource = fs.readFileSync(path.join(extensionDir, "popup.js"), "utf8");
const contentSource = fs.readFileSync(path.join(extensionDir, "content.js"), "utf8");
const backgroundSource = fs.readFileSync(path.join(extensionDir, "background.js"), "utf8");
const resolversSource = fs.readFileSync(path.join(extensionDir, "site-resolvers.js"), "utf8");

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
const stripchatMasterUrl =
  "https://edge-hls.doppiocdn.net/hls/296988889/master/296988889_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0";
const stripchatVariantUrl =
  "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9";
const stripchatVariant480Url =
  "https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_480p.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9";
const stripchatMasterText = `#EXTM3U
#EXT-X-VERSION:6
#EXT-X-MOUFLON:PSCH:v2:Fq6m2TO2ZeBkRPm9
#EXT-X-MOUFLON:PSCH:v2:OLzu7QlySkG2fVRn
#EXT-X-STREAM-INF:BANDWIDTH=224153,RESOLUTION=1280x720,NAME="720p"
${stripchatVariantUrl}
#EXT-X-STREAM-INF:BANDWIDTH=650000,RESOLUTION=854x480,NAME="480p"
${stripchatVariant480Url}
`;
const multiMasterText = `#EXTM3U
#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=1280x720
720p-low.m3u8
#EXT-X-STREAM-INF:BANDWIDTH=2800000,RESOLUTION=1280x720
720p-high.m3u8
#EXT-X-STREAM-INF:BANDWIDTH=4500000,RESOLUTION=1920x1080
1080p.m3u8
`;
const stripchatVariantText = `#EXTM3U
#EXT-X-MOUFLON:PSCH:v2:Fq6m2TO2ZeBkRPm9
#EXT-X-TARGETDURATION:2
#EXT-X-MEDIA-SEQUENCE:1028
#EXT-X-MAP:URI="https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_init_OftM92sVyYFsLlVs.mp4"
#EXTINF:1.998,
#EXT-X-MOUFLON:URI:https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1028_QzMc9HgYHQ89gN5LIIBLnC_1798196809.mp4
https://media-hls.doppiocdn.net/b-hls-28/media.mp4
#EXTINF:1.960,
#EXT-X-MOUFLON:URI:https://media-hls.doppiocdn.net/b-hls-28/296988889/296988889_1007_QvEgubsolEeRld1LqAInlF_1798196767.mp4
https://media-hls.doppiocdn.net/b-hls-28/media.mp4
`;

const multiBase = "https://cdn.example.com/live/";
const routes = new Map([
  [stripchatMasterUrl, { text: stripchatMasterText }],
  [stripchatVariantUrl, { text: stripchatVariantText }],
  [stripchatVariant480Url, { text: stripchatVariantText }],
  ["https://cdn.example.com/live/master.m3u8", { text: masterText }],
  ["https://cdn.example.com/live/720p/index.m3u8", { text: liveMediaText }],
  ["https://cdn.example.com/live/multi.m3u8", { text: multiMasterText }],
  [`${multiBase}720p-low.m3u8`, { text: siteVariantText }],
  [`${multiBase}720p-high.m3u8`, { text: siteVariantText }],
  [`${multiBase}1080p.m3u8`, { text: siteVariantText }],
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
vm.runInContext(resolversSource, popupContext, { filename: "site-resolvers.js" });
vm.runInContext(senderSource, popupContext, { filename: "sender.js" });
vm.runInContext(
  popupSource + "\n;globalThis.__test = { parseHlsPlaylist, enrichHlsCandidates, mergeCandidates, classifyByUrl, isChunkFileCandidate, hasWholeFileEvidence, siteResolutionMessage, buildPayload, pickStreamForSidebar, selectVariantForHeight };",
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
assert.equal(parsedMaster.variantDetails.length, 2, "only STREAM-INF variants have resolution metadata");
assert.deepEqual(
  [...parsedMaster.variantDetails.map((detail) => [detail.url, detail.width, detail.height, detail.bandwidth])],
  [
    ["https://cdn.example.com/live/360p/index.m3u8", 640, 360, 800000],
    ["https://cdn.example.com/live/720p/index.m3u8", 1280, 720, 2500000],
  ],
  "master variant resolution/bandwidth attributes are parsed",
);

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

assert.ok(urls.includes("https://cdn.example.com/live/360p/index.m3u8"), "360p variant stream emitted");
assert.ok(urls.includes("https://cdn.example.com/live/720p/index.m3u8"), "720p variant stream emitted");
assert.ok(!urls.includes("https://cdn.example.com/live/master.m3u8"), "master expanded into one stream per resolution");
assert.ok(urls.includes("https://media.example.com/live.m3u8"), "media playlist kept");
assert.ok(urls.includes("https://site.example/assets/variant/index.m3u8"), "page-source master expanded to its variant");
assert.ok(!urls.includes("https://site.example/assets/live.m3u8"), "page-source master itself is replaced by its resolution");
assert.ok(urls.includes("https://files.example.org/videos/movie.mp4"), "unrelated large mp4 kept");
assert.ok(urls.includes("https://other.example.org/12345.mp4"), "whole-file-evidence numeric mp4 kept");
assert.equal(merged.chunkCount, 6, "segment-named and small script-fetched files counted as chunks");
assert.equal(urls.filter((url) => url === "https://cdn.example.com/live/720p/index.m3u8").length, 1, "captured variant is not duplicated beside the expanded master variant");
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
const cdn720 = byUrl.get("https://cdn.example.com/live/720p/index.m3u8");
assert.equal(cdn720.playlistType, "variant");
assert.equal(cdn720.width, 1280);
assert.equal(cdn720.height, 720);
assert.equal(cdn720.resolutionLabel, "720p");
assert.equal(cdn720.isLive, true, "live propagates from variant");
assert.ok(cdn720.title.includes("720p"), "resolution is added to the stream title");
const cdn360 = byUrl.get("https://cdn.example.com/live/360p/index.m3u8");
assert.equal(cdn360.width, 640);
assert.equal(cdn360.height, 360);
assert.equal(cdn360.resolutionLabel, "360p");
assert.equal(cdn360.isLive, true);
assert.equal(byUrl.get("https://media.example.com/live.m3u8").playlistType, "media");
assert.equal(byUrl.get("https://media.example.com/live.m3u8").isLive, false);
const siteVariant = byUrl.get("https://site.example/assets/variant/index.m3u8");
assert.equal(siteVariant.playlistType, "variant");
assert.equal(siteVariant.isLive, true, "live found via variant probe");
assert.equal(siteVariant.from.includes("source"), true);

// First item is the highest-resolution variant of the first master.
assert.equal(enriched[0].kind, "hls");
assert.equal(enriched[0].playlistType, "variant");
assert.equal(enriched[0].height, 720);

// One stream per resolution, highest bitrate wins for duplicate resolutions.
const multiMerged = popup.mergeCandidates(
  { id: 7, title: "Multi", url: "https://example.com/multi" },
  [{
    url: "https://cdn.example.com/live/multi.m3u8",
    kind: "hls",
    contentType: "application/vnd.apple.mpegurl",
    resourceType: "xmlhttprequest",
    httpStatus: 200,
    from: "network",
  }],
  null,
);
const multiEnriched = await popup.enrichHlsCandidates(multiMerged.supported);
assert.deepEqual(
  [...multiEnriched.map((item) => item.url)],
  [
    "https://cdn.example.com/live/1080p.m3u8",
    "https://cdn.example.com/live/720p-high.m3u8",
  ],
  "one item per resolution; lower-bitrate duplicate 720p variant is dropped",
);
assert.equal(multiEnriched[0].width, 1920);
assert.equal(multiEnriched[0].height, 1080);
assert.equal(multiEnriched[1].width, 1280);
assert.equal(multiEnriched[1].height, 720);
assert.equal(multiEnriched[0].resolutionLabel, "1080p");
assert.equal(multiEnriched[1].resolutionLabel, "720p");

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
assert.ok(mixedUrls.includes("https://cdn.example.com/live/720p/index.m3u8"));
assert.ok(mixedUrls.includes("https://cdn.example.com/live/360p/index.m3u8"));
assert.ok(!mixedUrls.includes("https://cdn.example.com/live/master.m3u8"));
assert.ok(mixedUrls.includes("https://cdn.example.com/live/trailer.mp4"), "whole direct file beside a playlist kept");

/* ---------------- site resolver tests ---------------- */

const stripchatState = {
  viewCam: {
    streamName: "ignored-when-id-present",
    model: {
      id: 296988889,
      username: "itslittlelucia",
      name: "Lucia",
      isLive: true,
      status: "public",
      avatarUrlThumb: "https://img.doppiocdn.net/avatar.jpg",
      previewUrlThumbBig: "https://img.doppiocdn.net/preview.jpg",
    },
  },
  configV3: {
    initialCommon: {
      hlsStreamHost: "doppiocdn.net",
      defaultHlsStreamHost: "doppiocdn.media",
    },
    static: { hlsStreamHost: "old.do" },
  },
};
const stripchatHtml = `<!doctype html><html><head><script>if (window.__PRELOADED_STATE__ === undefined) { console.log("waiting"); }</script>
<script>window.__PRELOADED_STATE__ = ${JSON.stringify(stripchatState)};</script></head><body></body></html>`;

const resolverCalls = [];
const resolverRoutes = new Map([
  [
    "https://stripchat.com/listmodel",
    { text: '<html><script>window.__PRELOADED_STATE__ = {};</script></html>', contentType: "text/html" },
  ],
  [
    "https://stripchat.com/api/front/v2/models?limit=50&offset=0&primaryTag=girls",
    {
      json: {
        blocks: [{
          models: [
            { id: 7, username: "someone_else", isLive: true, status: "public" },
            {
              id: 123456,
              username: "ListModel",
              isLive: true,
              status: "public",
              avatarUrlThumb: "https://img.doppiocdn.net/list.jpg",
            },
          ],
        }],
      },
    },
  ],
  [
    "https://stripchat.com/Creamykat",
    {
      text: `<!doctype html><html><head><script>window.__PRELOADED_STATE__ = ${JSON.stringify({
        viewCam: {
          streamName: "",
          model: {
            id: 296119701,
            username: "Creamykat",
            name: "Creamy",
            isLive: true,
            status: "public",
          },
        },
        configV3: { initialCommon: { hlsStreamHost: "doppiocdn.net" } },
      })};</script></head><body></body></html>`,
      contentType: "text/html",
    },
  ],
  [
    "https://stripchat.com/blockedmodel",
    { text: '<html><script>window.__PRELOADED_STATE__ = {};</script></html>', contentType: "text/html" },
  ],
  [
    "https://manifest-server.naiadsystems.com/live/s:streammodel.json?last=load&format=mp4-hls",
    {
      json: {
        formats: {
          "mp4-hls": {
            encodings: [
              { location: "https://cdn.streamate.example/360p.m3u8", videoWidth: 640, videoHeight: 360, bandwidth: 800000 },
              { location: "https://cdn.streamate.example/720p.m3u8", videoWidth: 1280, videoHeight: 720, bandwidth: 2400000 },
              { location: "https://cdn.streamate.example/720p-low.m3u8", videoWidth: 1280, videoHeight: 720, bandwidth: 1500000 },
            ],
          },
        },
      },
    },
  ],
]);
const resolverContext = vm.createContext({
  console,
  URL,
  AbortController,
  setTimeout,
  clearTimeout,
  Response,
  Headers,
  fetch: async (input, init) => {
    const url = typeof input === "string" ? input : input.url;
    resolverCalls.push({ url, init });
    const route = resolverRoutes.get(url);
    if (!route) {
      throw new Error(`No resolver fetch stub for ${url}`);
    }
    if (route.json !== undefined) {
      return new Response(JSON.stringify(route.json), {
        status: 200,
        headers: { "content-type": "application/json" },
      });
    }
    return new Response(route.text, {
      status: 200,
      headers: { "content-type": route.contentType || "text/html" },
    });
  },
});
vm.runInContext(resolversSource, resolverContext, { filename: "site-resolvers.js" });
const sites = resolverContext.SideHosSites;

const stripRoom = sites.parseRoomPage("https://stripchat.com/itslittlelucia");
assert.equal(stripRoom.siteId, "stripchat");
assert.equal(stripRoom.siteName, "Stripchat");
assert.equal(stripRoom.name, "itslittlelucia");
assert.equal(stripRoom.url, "https://stripchat.com/itslittlelucia");
assert.equal(sites.parseRoomPage("https://stripchat.com/"), null, "home page is not a room");
assert.equal(sites.parseRoomPage("https://stripchat.com/girls/"), null, "listing page is not a room");
assert.equal(sites.parseRoomPage("https://stripchat.com/apps/"), null, "static page is not a room");
assert.equal(sites.parseRoomPage("https://example.com/room"), null, "unsupported host is not a room");
assert.equal(sites.parseRoomPage("https://chaturbate.com/some_model/").name, "some_model");
assert.equal(sites.parseRoomPage("https://live.fc2.com/123456/").siteId, "fc2live");
assert.equal(sites.parseRoomPage("https://www.myfreecams.com/#SomeModel").name, "SomeModel");
assert.equal(sites.parseRoomPage("https://www.flirt4free.com/?model=SomeModel").name, "SomeModel");

const parsedStripchatInfo = sites.extractStripchatStateFromHtml(stripchatHtml);
assert.equal(parsedStripchatInfo.modelId, "296988889");
assert.equal(parsedStripchatInfo.username, "itslittlelucia");
assert.equal(parsedStripchatInfo.isLive, true);
assert.equal(parsedStripchatInfo.status, "public");
assert.equal(parsedStripchatInfo.hlsStreamHost, "doppiocdn.net", "initialCommon host wins over stale static host");
assert.equal(parsedStripchatInfo.poster, "https://img.doppiocdn.net/avatar.jpg");
assert.equal(
  sites.buildStripchatMasterUrl(parsedStripchatInfo),
  stripchatMasterUrl,
);
assert.equal(
  sites.buildStripchatMasterUrl({ modelId: "9", hlsStreamHost: "bad..host" }),
  "https://edge-hls.doppiocdn.com/hls/9/master/9_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0",
  "unexpected host falls back to doppiocdn.com",
);

const resolvedStripchat = await sites.resolveRoomStream(stripRoom, {
  scan: { site: { stripchat: parsedStripchatInfo } },
});
assert.equal(resolvedStripchat.status, "resolved");
assert.equal(resolvedStripchat.stream.url, stripchatMasterUrl);
assert.equal(resolvedStripchat.stream.kind, "hls");
assert.equal(resolvedStripchat.stream.title, "itslittlelucia");
assert.equal(resolvedStripchat.stream.poster, "https://img.doppiocdn.net/avatar.jpg");
assert.equal(resolvedStripchat.stream.isLive, true);
assert.equal(resolvedStripchat.stream.referer, "https://stripchat.com/itslittlelucia");
assert.equal(
  resolverCalls.length,
  0,
  "inline page state avoids an extra room-page fetch",
);

const offlineStripchat = await sites.resolveRoomStream(stripRoom, {
  scan: { site: { stripchat: { ...parsedStripchatInfo, isLive: false } } },
});
assert.equal(offlineStripchat.status, "offline");
const privateStripchat = await sites.resolveRoomStream(stripRoom, {
  scan: { site: { stripchat: { ...parsedStripchatInfo, status: "private" } } },
});
assert.equal(privateStripchat.status, "private");

const listRoom = sites.parseRoomPage("https://stripchat.com/listmodel");
const listResolved = await sites.resolveRoomStream(listRoom, { scan: null });
assert.equal(listResolved.status, "resolved");
assert.equal(
  listResolved.stream.url,
  "https://edge-hls.doppiocdn.com/hls/123456/master/123456_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0",
  "listing API fallback resolves the numeric model id",
);
assert.equal(listResolved.stream.title, "ListModel");
assert.ok(
  resolverCalls.some((call) => call.url === "https://stripchat.com/listmodel" && call.init.credentials === "include"),
  "room page fetch sends cookies",
);
assert.ok(
  resolverCalls.some((call) => call.url.includes("/api/front/v2/models?limit=50&offset=0")),
  "listing fallback uses the accepted limit=50 page size",
);

// A stale SPA __PRELOADED_STATE__ from a previous room must not resolve the
// new room to the old model's stream.
const creamyRoom = sites.parseRoomPage("https://stripchat.com/Creamykat");
const creamyResolved = await sites.resolveRoomStream(creamyRoom, {
  scan: { site: { stripchat: parsedStripchatInfo } },
});
assert.equal(creamyResolved.status, "resolved");
assert.equal(
  creamyResolved.stream.url,
  "https://edge-hls.doppiocdn.net/hls/296119701/master/296119701_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0",
  "stale room state is ignored and the current room page is fetched instead",
);
assert.equal(creamyResolved.stream.title, "Creamykat");

// If the room page is blocked, observed HLS traffic still yields the canonical
// master playlist (and low-latency / variant URLs canonicalise to it).
const blockedRoom = sites.parseRoomPage("https://stripchat.com/blockedmodel");
const blockedResolved = await sites.resolveRoomStream(blockedRoom, {
  scan: { site: {}, playlists: [], resources: [] },
  candidates: [{
    url: "https://edge-hls.doppiocdn.net/hls/221643316/master/221643316_auto.m3u8?playlistType=lowLatency",
    kind: "hls",
  }],
});
assert.equal(blockedResolved.status, "resolved");
assert.equal(
  blockedResolved.stream.url,
  "https://edge-hls.doppiocdn.net/hls/221643316/master/221643316_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0",
  "observed StripChat HLS URL resolves when the room page has no state",
);
assert.equal(
  sites.canonicalizeStripchatHlsUrl(
    "https://media-hls.doppiocdn.net/b-hls-34/221643316/221643316_720p.m3u8?playlistType=lowLatency&preferredVideoCodec=h264&psch=v2&pkey=NTK9aqcLmNFMWrpQ",
  ),
  "https://edge-hls.doppiocdn.net/hls/221643316/master/221643316_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0",
  "StripChat variant playlists canonicalise to the standard master",
);
assert.equal(
  sites.canonicalizeStripchatHlsUrl("https://preview.doppiocdn.net/other-model/master.m3u8"),
  "",
  "unrelated preview URLs are not rewritten",
);

// Streamate returns per-quality encodings instead of a master playlist; the
// resolver exposes one playable stream per resolution (highest bitrate wins
// when two encodings share a resolution).
const streamateRoom = sites.parseRoomPage("https://streamate.com/cam/streammodel");
const streamateResolved = await sites.resolveRoomStream(streamateRoom, {});
assert.equal(streamateResolved.status, "resolved");
assert.equal(streamateResolved.streams.length, 2, "one stream per Streamate resolution");
assert.deepEqual(
  [...streamateResolved.streams.map((stream) => stream.url)],
  [
    "https://cdn.streamate.example/720p.m3u8",
    "https://cdn.streamate.example/360p.m3u8",
  ],
);
assert.equal(streamateResolved.streams[0].height, 720);
assert.equal(streamateResolved.streams[0].width, 1280);
assert.equal(streamateResolved.streams[0].title, "streammodel · 720p");
assert.equal(streamateResolved.streams[1].height, 360);
assert.equal(streamateResolved.streams[1].title, "streammodel · 360p");
assert.equal(streamateResolved.stream.url, "https://cdn.streamate.example/720p.m3u8");
const streamateMerged = popup.mergeCandidates(
  { id: 30, title: "streammodel - Streamate", url: "https://streamate.com/cam/streammodel" },
  [],
  null,
  { room: streamateRoom, result: streamateResolved },
);
assert.equal(streamateMerged.supported.length, 2);
assert.ok(streamateMerged.supported.every((item) => item.from.includes("site")));
assert.equal(streamateMerged.supported[0].height, 720);
assert.equal(streamateMerged.supported[1].height, 360);

// A resolved StripChat room replaces all preview/template noise with the
// canonical master playlist, and enrich probes it as a live master.
const stripchatScan = {
  title: "itslittlelucia - StripChat",
  site: { stripchat: parsedStripchatInfo },
  videos: [{
    url: "blob:https://stripchat.com/123",
    urls: ["blob:https://stripchat.com/123"],
    isBlob: true,
    title: "Live",
  }],
  playlists: [
    "https://edge-hls.{cdnHost}/hls/{streamName}/master/{streamName}{suffix}.m3u8",
    "https://preview.doppiocdn.net/other-model/master.m3u8",
  ],
  resources: [],
};
const stripchatNetwork = [
  {
    url: "https://preview.doppiocdn.net/other-model/master.m3u8",
    kind: "hls",
    contentType: "application/vnd.apple.mpegurl",
    resourceType: "xmlhttprequest",
    httpStatus: 200,
    from: "network",
  },
];
const stripchatResolution = { room: stripRoom, result: resolvedStripchat };
const stripchatMerged = popup.mergeCandidates(
  { id: 20, title: "itslittlelucia - StripChat", url: "https://stripchat.com/itslittlelucia" },
  stripchatNetwork,
  stripchatScan,
  stripchatResolution,
);
assert.deepEqual(
  [...stripchatMerged.supported.map((item) => item.url)],
  [stripchatMasterUrl],
  "only the resolver's canonical stream is offered on a StripChat room page",
);
assert.equal(stripchatMerged.supported[0].from.includes("site"), true);
assert.equal(stripchatMerged.supported[0].siteName, "Stripchat");
assert.equal(stripchatMerged.supported[0].title, "itslittlelucia");
assert.equal(stripchatMerged.supported[0].isLive, true);
assert.equal(stripchatMerged.supported[0].poster, "https://img.doppiocdn.net/avatar.jpg");
assert.equal(stripchatMerged.unsupported.length, 0, "resolved stream suppresses the blob-player warning");
assert.equal(stripchatMerged.chunkCount, 0);
const stripchatEnriched = await popup.enrichHlsCandidates(stripchatMerged.supported);
assert.equal(stripchatEnriched.length, 2, "StripChat master expands to one stream per resolution");
assert.deepEqual(
  [...stripchatEnriched.map((item) => item.url)],
  [stripchatVariantUrl, stripchatVariant480Url],
  "StripChat variants are ordered highest resolution first",
);
assert.equal(stripchatEnriched[0].playlistType, "variant");
assert.equal(stripchatEnriched[0].width, 1280);
assert.equal(stripchatEnriched[0].height, 720);
assert.equal(stripchatEnriched[0].title, "itslittlelucia · 720p");
assert.equal(stripchatEnriched[0].isLive, true, "LIVE propagates from the MOUFLON variant");
assert.equal(stripchatEnriched[1].width, 854);
assert.equal(stripchatEnriched[1].height, 480);
assert.equal(stripchatEnriched[1].title, "itslittlelucia · 480p");
assert.ok(stripchatEnriched.every((item) => item.from.includes("site")));
assert.ok(
  calls.some((call) => call.url === stripchatMasterUrl && call.init.credentials === "include"),
  "StripChat master was probed with cookies",
);
assert.ok(
  calls.some((call) => call.url === stripchatVariantUrl),
  "StripChat variant was probed for live metadata",
);
assert.ok(
  calls.some((call) => call.url === stripchatVariant480Url),
  "StripChat 480p variant was probed too",
);

// Offline/private rooms suppress unrelated preview streams and explain why.
const offlineMerged = popup.mergeCandidates(
  { id: 21, title: "itslittlelucia - StripChat", url: "https://stripchat.com/itslittlelucia" },
  stripchatNetwork,
  stripchatScan,
  { room: stripRoom, result: offlineStripchat },
);
assert.deepEqual([...offlineMerged.supported], []);
assert.deepEqual([...offlineMerged.unsupported], []);
const offlineMessage = popup.siteResolutionMessage({ room: stripRoom, result: offlineStripchat });
assert.equal(offlineMessage.summary, "Stream is offline");
assert.equal(offlineMessage.title, "Stripchat room is offline");

// A resolver transport error keeps generic candidates as a fallback.
const errorResolution = { room: stripRoom, result: { status: "error", detail: "network down" } };
const errorMerged = popup.mergeCandidates(
  { id: 22, title: "itslittlelucia - StripChat", url: "https://stripchat.com/itslittlelucia" },
  [{
    url: "https://cdn.example.com/live/master.m3u8",
    kind: "hls",
    contentType: "application/vnd.apple.mpegurl",
    resourceType: "xmlhttprequest",
    httpStatus: 200,
    from: "network",
  }],
  { title: "itslittlelucia - StripChat", videos: [], resources: [], playlists: [] },
  errorResolution,
);
assert.ok(errorMerged.supported.some((item) => item.url === "https://cdn.example.com/live/master.m3u8"));
assert.equal(popup.siteResolutionMessage(errorResolution).summary, "Couldn't resolve stream");

// An inconclusive resolver result (not-found) must also fall back to captured
// HLS traffic instead of hiding a playable stream behind "No playable stream".
const notFoundResolution = { room: stripRoom, result: { status: "not-found" } };
const notFoundMerged = popup.mergeCandidates(
  { id: 24, title: "itslittlelucia - StripChat", url: "https://stripchat.com/itslittlelucia" },
  [{
    url: "https://media-hls.doppiocdn.net/b-hls-34/296988889/296988889_720p.m3u8?playlistType=lowLatency&preferredVideoCodec=h264&psch=v2&pkey=NTK9aqcLmNFMWrpQ",
    kind: "hls",
    contentType: "application/vnd.apple.mpegurl",
    resourceType: "xmlhttprequest",
    httpStatus: 200,
    from: "network",
  }],
  { title: "itslittlelucia - StripChat", videos: [], resources: [], playlists: [] },
  notFoundResolution,
);
assert.deepEqual(
  [...notFoundMerged.supported.map((item) => item.url)],
  [stripchatMasterUrl],
  "not-found falls back to the canonical master built from captured traffic",
);
assert.equal(notFoundMerged.supported[0].from.includes("network"), true);

// Health-check playlists are never offered, and browser unread prefixes are
// stripped from page/video titles.
const noiseMerged = popup.mergeCandidates(
  { id: 23, title: "(7) Rakses2 Cam Model: Free Live Sex Show & Chat | Stripchat", url: "https://stripchat.com/Rakses2" },
  [
    {
      url: "https://edge-hls.doppiocdn.net/ping.m3u8",
      kind: "hls",
      contentType: "application/vnd.apple.mpegurl",
      resourceType: "xmlhttprequest",
      httpStatus: 200,
      from: "network",
    },
    {
      url: "https://media-hls.doppiocdn.net/b-hls-32/221643316/221643316_480p.m3u8?playlistType=lowLatency",
      kind: "hls",
      contentType: "application/vnd.apple.mpegurl",
      resourceType: "xmlhttprequest",
      httpStatus: 200,
      from: "network",
    },
  ],
  { title: "(7) Rakses2 Cam Model: Free Live Sex Show & Chat | Stripchat", videos: [], resources: [], playlists: [] },
);
assert.deepEqual(
  [...noiseMerged.supported.map((item) => item.url)],
  ["https://edge-hls.doppiocdn.net/hls/221643316/master/221643316_auto.m3u8?psch=v2&pkey=Fq6m2TO2ZeBkRPm9&_HLS_msn=1&_HLS_part=0"],
  "ping/health-check playlists are filtered out and the variant becomes the canonical master",
);
assert.equal(
  noiseMerged.supported[0].title,
  "Rakses2 Cam Model: Free Live Sex Show & Chat | Stripchat",
  "leading unread count is removed from the fallback title",
);

// The payload tells SideHos whether a stream is live, so live streams can
// hide the progress bar in the panel.
const livePayload = await popup.buildPayload(
  { url: "https://cdn.example.com/live/720p.m3u8", kind: "hls", title: "Live", isLive: true, from: [] },
  { id: 9, url: "https://example.com/live" },
);
assert.equal(livePayload.isLive, true, "live streams are flagged in the API payload");
const vodPayload = await popup.buildPayload(
  { url: "https://cdn.example.com/vod/movie.mp4", kind: "file", title: "Movie", isLive: false, from: [] },
  { id: 9, url: "https://example.com/vod" },
);
assert.equal(vodPayload.isLive, false, "pre-recorded videos are flagged as not live");

/* ---------------- content.js tests ---------------- */

let listener = null;
const html = String.raw`<html><body><video></video><script>window.__STATE__ = {"hls":"https:\/\/cdn.example.com\/live\/master.m3u8?token=abc&amp;x=1","rel":"\/streams\/live.m3u8","rel2":"/other/live.m3u8","escaped":"https://cdn2.example.com\u002Flive\u002Fplay.m3u8","proto":"\/\/cdn3.example.com\/live\/x.m3u8","template":"https:\/\/edge-hls.{cdnHost}\/hls\/{streamName}\/master\/{streamName}{suffix}.m3u8","ping":"https:\/\/edge-hls.doppiocdn.net\/ping.m3u8"};</script></body></html>`;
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
assert.ok(
  scanResult.playlists.every((playlist) => !playlist.includes("{") && !playlist.includes("%7B")),
  "URL templates with {placeholders} are ignored",
);
assert.ok(
  scanResult.playlists.every((playlist) => !/\/ping\.m3u8$/i.test(playlist)),
  "health-check ping playlists are ignored",
);

// StripChat room pages expose their stream id and host in __PRELOADED_STATE__.
let stripchatListener = null;
const stripchatContentContext = vm.createContext({
  console,
  URL,
  Promise,
  document: {
    documentElement: { innerHTML: `<html><body><script>window.__PRELOADED_STATE__ = ${JSON.stringify(stripchatState)};</script></body></html>` },
    title: "itslittlelucia - StripChat",
    querySelectorAll: (selector) => (selector === "script"
      ? [{ textContent: `window.__PRELOADED_STATE__ = ${JSON.stringify(stripchatState)};` }]
      : []),
  },
  location: { href: "https://stripchat.com/itslittlelucia", hostname: "stripchat.com" },
  performance: { getEntriesByType: () => [] },
  browser: { runtime: { onMessage: { addListener: (fn) => { stripchatListener = fn; } } } },
});
vm.runInContext(contentSource, stripchatContentContext, { filename: "content.js" });
const stripchatContentScan = await stripchatListener({ type: "sidehos:scan" });
assert.equal(stripchatContentScan.site.stripchat.modelId, "296988889");
assert.equal(stripchatContentScan.site.stripchat.isLive, true);
assert.equal(stripchatContentScan.site.stripchat.hlsStreamHost, "doppiocdn.net");
assert.equal(stripchatContentScan.site.stripchat.poster, "https://img.doppiocdn.net/avatar.jpg");
assert.equal(stripchatContentScan.site.stripchat.username, "itslittlelucia");

// StripChat keeps the old room's state script after client-side navigation;
// content.js must not report that stale state for the new room URL.
let staleStripchatListener = null;
const staleStripchatContext = vm.createContext({
  console,
  URL,
  Promise,
  document: {
    documentElement: { innerHTML: `<html><body><script>window.__PRELOADED_STATE__ = ${JSON.stringify(stripchatState)};</script></body></html>` },
    title: "Creamykat - StripChat",
    querySelectorAll: (selector) => (selector === "script"
      ? [{ textContent: `window.__PRELOADED_STATE__ = ${JSON.stringify(stripchatState)};` }]
      : []),
  },
  location: {
    href: "https://stripchat.com/Creamykat",
    hostname: "stripchat.com",
    pathname: "/Creamykat",
  },
  performance: { getEntriesByType: () => [] },
  browser: { runtime: { onMessage: { addListener: (fn) => { staleStripchatListener = fn; } } } },
});
vm.runInContext(contentSource, staleStripchatContext, { filename: "content.js" });
const staleStripchatScan = await staleStripchatListener({ type: "sidehos:scan" });
assert.equal(
  staleStripchatScan.site.stripchat,
  undefined,
  "stale StripChat state for a different room is ignored",
);

/* ---------------- background.js tests ---------------- */

const noop = { addListener() {} };
const createdMenus = [];
const notifications = [];
const postedPayloads = [];
const backgroundFetchCalls = [];
let contextClickHandler = null;
let onInstalledHandler = null;
const backgroundRoutes = new Map([
  ["https://cdn.example.com/live/master.m3u8", { text: masterText }],
  ["https://cdn.example.com/live/360p/index.m3u8", { text: siteVariantText }],
  ["https://cdn.example.com/live/720p/index.m3u8", { text: siteVariantText }],
  [
    "https://example.com/article",
    {
      text: `<!doctype html><html><head><title>Article page</title></head><body><script>const src = "https:\\/\\/cdn.example.com\\/live\\/master.m3u8";</script><video src="https://cdn.example.com/movie.mp4"></video></body></html>`,
      contentType: "text/html",
    },
  ],
]);
const jsonResponse = (data) => new Response(JSON.stringify(data), {
  status: 200,
  headers: { "content-type": "application/json" },
});
const backgroundContext = vm.createContext({
  console,
  URL,
  AbortController,
  Promise,
  Response,
  Headers,
  navigator: { userAgent: "test" },
  // Pending-request expiry timers are not under test; avoid keeping Node alive.
  setTimeout: () => 0,
  clearTimeout: () => {},
  fetch: async (input, init) => {
    const url = typeof input === "string" ? input : input.url;
    backgroundFetchCalls.push({ url, init });
    if (url === "http://127.0.0.1:47831/api/health") {
      return jsonResponse({ app: "SideHos", version: "1.0.0", ok: true, port: 47831 });
    }
    if (url === "http://127.0.0.1:47831/api/panel-size") {
      return jsonResponse({ panelWidthDip: 420, videoHeightDip: 204, videoHeightPixels: 306, scale: 1.5 });
    }
    if (url === "http://127.0.0.1:47831/api/videos" && init && init.method === "POST") {
      const body = JSON.parse(init.body);
      postedPayloads.push(body);
      const first = body.videos[0];
      return jsonResponse({
        accepted: 1,
        duplicates: 0,
        rejected: 0,
        results: [{ url: first.url, status: "added", id: "added-1", title: first.title || "Video" }],
      });
    }
    const route = backgroundRoutes.get(url);
    if (!route) {
      throw new Error(`No background fetch stub for ${url}`);
    }
    return new Response(route.text, {
      status: 200,
      headers: { "content-type": route.contentType || "application/vnd.apple.mpegurl" },
    });
  },
  browser: {
    storage: { session: { get: async () => ({}), set: async () => {}, remove: async () => {} } },
    runtime: {
      onMessage: noop,
      onInstalled: { addListener: (fn) => { onInstalledHandler = fn; } },
      onStartup: noop,
      getURL: (resource) => `moz-extension://test/${resource}`,
    },
    webRequest: {
      onBeforeRequest: noop,
      onBeforeSendHeaders: noop,
      onHeadersReceived: noop,
      onCompleted: noop,
      onErrorOccurred: noop,
    },
    tabs: {
      onUpdated: noop,
      onRemoved: noop,
      get: async (tabId) => ({ id: tabId, url: "https://example.com/page", title: "Page" }),
      query: async () => [],
      sendMessage: async () => null,
    },
    scripting: { executeScript: async () => [] },
    cookies: { getAll: async () => [] },
    contextMenus: {
      create: (item) => createdMenus.push(item),
      removeAll: async () => {},
      onClicked: { addListener: (fn) => { contextClickHandler = fn; } },
    },
    notifications: { create: async (id, options) => { notifications.push({ id, options }); } },
  },
});
vm.runInContext(resolversSource, backgroundContext, { filename: "site-resolvers.js" });
vm.runInContext(senderSource, backgroundContext, { filename: "sender.js" });
vm.runInContext(
  backgroundSource + "\n;globalThis.__test = { classifyCandidate, onBeforeSendHeaders, onHeadersReceived, getCandidatesForTab, onTabUpdated, registerContextMenus, onContextMenuClicked, sendLinkToSideHos, sendTabToSideHos, extractPlaylistsFromHtml };",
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
  ["https://edge-hls.doppiocdn.net/ping.m3u8", "application/vnd.apple.mpegurl", null],
  ["https://cdn.example.com/healthcheck.m3u8", "application/vnd.apple.mpegurl", null],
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

// SPA navigation: tabs.onUpdated resets the tab's captures on a route change
// so traffic captured for the new room survives after the reset while the old
// room's captures do not leak across.
const oldRoomUrl = "https://stripchat.com/Premium_destruction";
const newRoomUrl = "https://stripchat.com/Creamykat";
await bg.getCandidatesForTab(11, oldRoomUrl);
const spaHeaders = [{ name: "Referer", value: oldRoomUrl }];
bg.onBeforeSendHeaders({
  requestId: "req-old-room",
  tabId: 11,
  url: "https://edge-hls.doppiocdn.net/hls/248987051/master/248987051_auto.m3u8?playlistType=lowLatency",
  method: "GET",
  type: "xmlhttprequest",
  requestHeaders: spaHeaders,
});
bg.onHeadersReceived({
  requestId: "req-old-room",
  tabId: 11,
  url: "https://edge-hls.doppiocdn.net/hls/248987051/master/248987051_auto.m3u8?playlistType=lowLatency",
  statusCode: 200,
  type: "xmlhttprequest",
  responseHeaders: [{ name: "Content-Type", value: "application/vnd.apple.mpegurl" }],
});
await bg.onTabUpdated(11, { url: newRoomUrl });
bg.onBeforeSendHeaders({
  requestId: "req-new-room",
  tabId: 11,
  url: "https://edge-hls.doppiocdn.net/hls/296119701/master/296119701_auto.m3u8?playlistType=lowLatency",
  method: "GET",
  type: "xmlhttprequest",
  requestHeaders: [{ name: "Referer", value: "https://stripchat.com/" }],
});
bg.onHeadersReceived({
  requestId: "req-new-room",
  tabId: 11,
  url: "https://edge-hls.doppiocdn.net/hls/296119701/master/296119701_auto.m3u8?playlistType=lowLatency",
  statusCode: 200,
  type: "xmlhttprequest",
  responseHeaders: [{ name: "Content-Type", value: "application/vnd.apple.mpegurl" }],
});
const spaCandidates = await bg.getCandidatesForTab(11, newRoomUrl);
assert.deepEqual(
  [...spaCandidates.candidates.map((item) => item.url)],
  ["https://edge-hls.doppiocdn.net/hls/296119701/master/296119701_auto.m3u8?playlistType=lowLatency"],
  "SPA route change keeps only candidates captured for the current room",
);
assert.equal(spaCandidates.pageUrl, newRoomUrl);


/* ---------------- resolution + context menu tests ---------------- */

// A master playlist is kept intact when auto-sending so SideHos can pick the
// variant from the live sidebar video height.
const masterOnlyMerged = popup.mergeCandidates(
  { id: 31, title: "itslittlelucia - StripChat", url: "https://stripchat.com/itslittlelucia" },
  stripchatNetwork,
  stripchatScan,
  stripchatResolution,
);
const masterKept = await popup.enrichHlsCandidates(masterOnlyMerged.supported, { expandMasters: false });
assert.equal(masterKept.length, 1, "master is not expanded for auto-send");
assert.equal(masterKept[0].url, stripchatMasterUrl, "master URL is kept for app-side resolution selection");
assert.equal(masterKept[0].playlistType, "master");
assert.equal(masterKept[0].isLive, true, "master inherits LIVE from variant probes");

// Resolver/sidebar resolution choice: smallest variant at or above the sidebar
// video height, else the largest one, with higher bandwidth breaking ties.
const sidebarVariants = [
  { url: "https://cdn.example.com/720.m3u8", kind: "hls", height: 720, bandwidth: 2400000 },
  { url: "https://cdn.example.com/360.m3u8", kind: "hls", height: 360, bandwidth: 800000 },
  { url: "https://cdn.example.com/480-low.m3u8", kind: "hls", height: 480, bandwidth: 1000000 },
  { url: "https://cdn.example.com/480-high.m3u8", kind: "hls", height: 480, bandwidth: 1500000 },
];
assert.equal(popup.pickStreamForSidebar(sidebarVariants, 306).url, "https://cdn.example.com/360.m3u8", "306px sidebar picks 360p");
assert.equal(popup.pickStreamForSidebar(sidebarVariants, 400).url, "https://cdn.example.com/480-high.m3u8", "480p tie picks highest bandwidth");
assert.equal(popup.pickStreamForSidebar(sidebarVariants, 1080).url, "https://cdn.example.com/720.m3u8", "large sidebar picks the largest available");
assert.equal(popup.pickStreamForSidebar(sidebarVariants, 100).url, "https://cdn.example.com/360.m3u8", "tiny sidebar picks the smallest available");
assert.equal(popup.pickStreamForSidebar(sidebarVariants, 0).url, "https://cdn.example.com/720.m3u8", "unknown sidebar keeps Auto (highest)");
assert.equal(
  popup.pickStreamForSidebar([
    { url: "https://cdn.example.com/master.m3u8", kind: "hls", playlistType: "master", from: ["network"] },
    ...sidebarVariants,
  ], 306).url,
  "https://cdn.example.com/master.m3u8",
  "a master playlist wins so SideHos chooses the variant itself",
);

// Context menu entries register on install/startup.
createdMenus.length = 0;
bg.registerContextMenus();
assert.equal(createdMenus.length, 2);
assert.equal(createdMenus[0].id, "sidehos-send-link");
assert.deepEqual([...createdMenus[0].contexts], ["link"]);
assert.equal(createdMenus[1].id, "sidehos-send-tab");
assert.deepEqual([...createdMenus[1].contexts], ["page", "tab"]);
assert.equal(typeof contextClickHandler, "function", "context menu click listener is wired");
assert.equal(typeof onInstalledHandler, "function", "onInstalled listener is wired");

// Right-click > Send tab to SideHos: captured HLS master is posted as a
// master (not a variant) and the sidebar size is read from the app.
const tabToSend = { id: 40, url: "https://example.com/watch", title: "Live page", cookieStoreId: "firefox-default" };
bg.onBeforeSendHeaders({
  requestId: "req-send-tab-master",
  tabId: tabToSend.id,
  url: "https://cdn.example.com/live/master.m3u8",
  method: "GET",
  type: "xmlhttprequest",
  requestHeaders: [{ name: "Referer", value: tabToSend.url }],
});
bg.onHeadersReceived({
  requestId: "req-send-tab-master",
  tabId: tabToSend.id,
  url: "https://cdn.example.com/live/master.m3u8",
  statusCode: 200,
  type: "xmlhttprequest",
  responseHeaders: [{ name: "Content-Type", value: "application/vnd.apple.mpegurl" }],
});
postedPayloads.length = 0;
notifications.length = 0;
const tabResult = await bg.onContextMenuClicked({ menuItemId: "sidehos-send-tab", tabId: tabToSend.id }, tabToSend);
assert.equal(tabResult.ok, true);
assert.equal(tabResult.targetHeight, 306, "sidebar video height is read from /api/panel-size");
assert.equal(postedPayloads.length, 1);
assert.equal(postedPayloads[0].videos.length, 1, "one stream is auto-sent");
assert.equal(postedPayloads[0].videos[0].url, "https://cdn.example.com/live/master.m3u8", "master stays a master");
assert.equal(postedPayloads[0].videos[0].kind, "hls");
assert.equal(postedPayloads[0].videos[0].isLive, true);
assert.equal(postedPayloads[0].videos[0].referer, tabToSend.url);
assert.ok(notifications.some((entry) => /Sent "/.test(entry.options.message)), "notification confirms the send");
assert.ok(backgroundFetchCalls.some((call) => call.url === "http://127.0.0.1:47831/api/panel-size"));
assert.ok(contextClickHandler && typeof contextClickHandler === "function");

// Right-click > Send link to SideHos on a direct HLS master link.
postedPayloads.length = 0;
const directLinkResult = await bg.onContextMenuClicked(
  { menuItemId: "sidehos-send-link", linkUrl: "https://cdn.example.com/live/master.m3u8" },
  { id: 41, url: "https://example.com/watch", cookieStoreId: "firefox-default" },
);
assert.equal(directLinkResult.ok, true);
assert.equal(postedPayloads[0].videos[0].url, "https://cdn.example.com/live/master.m3u8");
assert.equal(postedPayloads[0].videos[0].kind, "hls");
assert.equal(postedPayloads[0].videos[0].pageUrl, "https://cdn.example.com/live/master.m3u8");

// Right-click > Send link to SideHos on a generic page link reads its HTML and
// picks the embedded playlist.
postedPayloads.length = 0;
const pageLinkResult = await bg.onContextMenuClicked(
  { menuItemId: "sidehos-send-link", linkUrl: "https://example.com/article" },
  { id: 42, url: "https://example.com/", cookieStoreId: "firefox-default" },
);
assert.equal(pageLinkResult.ok, true);
assert.equal(postedPayloads[0].videos[0].url, "https://cdn.example.com/live/master.m3u8", "embedded playlist is sent");
assert.equal(postedPayloads[0].videos[0].title, "Article page");
assert.ok(
  bg.extractPlaylistsFromHtml("document.write('https:\\/\\/cdn.example.com\\/live\\/master.m3u8')", "https://example.com/")
    .includes("https://cdn.example.com/live/master.m3u8"),
  "escaped playlist URLs in link HTML are unescaped",
);
assert.equal(
  bg.extractPlaylistsFromHtml('<a href="https://edge-hls.doppiocdn.net/ping.m3u8">x</a>', "https://example.com/").length,
  0,
  "health-check playlists are ignored in link HTML",
);

// Nothing transferable produces a clear failure and no POST.
postedPayloads.length = 0;
const emptyLinkResult = await bg.onContextMenuClicked(
  { menuItemId: "sidehos-send-link", linkUrl: "https://example.com/missing" },
  { id: 43, url: "https://example.com/", cookieStoreId: "firefox-default" },
);
assert.equal(emptyLinkResult.ok, false);
assert.equal(postedPayloads.length, 0);
assert.ok(emptyLinkResult.message.length > 0);

console.log("ALL EXTENSION LOGIC TESTS PASSED");
