/*
 * SideHos popup.
 *
 * Finds the local SideHos bridge, asks the shared sender (sender.js) to merge
 * candidates reported by the background event page with what the page DOM
 * exposes, enriches each video with cookies and headers, and posts the
 * selection to the app.
 */

"use strict";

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

if (typeof document !== "undefined" &&
    typeof document.getElementById === "function" &&
    document.getElementById("videoList")) {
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
