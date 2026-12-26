/*
 * SideHos content script.
 *
 * Injected on demand by the popup. It reports what the page DOM knows about
 * each <video> (current source, poster, duration, DRM/MediaSource usage),
 * lists candidate media URLs from the Resource Timing buffer, and pulls HLS
 * playlist URLs out of the page source/embedded JSON (the same fallback
 * ShowMo uses to find live streams). It never downloads or alters page
 * content.
 */

(() => {
  "use strict";

  if (globalThis.__sidehosContentLoaded) {
    return;
  }
  globalThis.__sidehosContentLoaded = true;

  const MAX_TEXT = 180;

  function cleanText(value) {
    if (typeof value !== "string") {
      return "";
    }
    const cleaned = value.replace(/[\u0000-\u001f\u007f]+/g, " ").replace(/\s+/g, " ").trim();
    return cleaned.length > MAX_TEXT ? cleaned.slice(0, MAX_TEXT).trim() : cleaned;
  }

  function absoluteUrl(value) {
    if (typeof value !== "string" || !value.trim()) {
      return null;
    }
    try {
      return new URL(value.trim(), location.href).href;
    } catch {
      return null;
    }
  }

  function titleForVideo(video) {
    let title = video.getAttribute("title") || video.getAttribute("aria-label") || "";
    if (!title) {
      const labelledBy = video.getAttribute("aria-labelledby");
      if (labelledBy) {
        const label = document.getElementById(labelledBy);
        title = label && label.textContent ? label.textContent : "";
      }
    }
    if (!title) {
      const figure = video.closest("figure");
      const caption = figure ? figure.querySelector("figcaption") : null;
      title = caption && caption.textContent ? caption.textContent : "";
    }
    if (!title) {
      const parent = video.parentElement;
      if (parent && parent !== document.body) {
        const heading = parent.querySelector("h1, h2, h3, h4");
        title = heading && heading.textContent ? heading.textContent : "";
      }
    }
    return cleanText(title);
  }

  function collectVideos() {
    const videos = [];
    for (const video of document.querySelectorAll("video")) {
      const urls = [];
      const pushUrl = (value) => {
        const absolute = absoluteUrl(value);
        if (absolute && !urls.includes(absolute)) {
          urls.push(absolute);
        }
      };

      pushUrl(video.currentSrc);
      pushUrl(video.getAttribute("src"));
      pushUrl(video.src);
      for (const source of video.querySelectorAll("source")) {
        pushUrl(source.getAttribute("src"));
      }

      const primary = urls[0] || "";
      const isBlob = urls.some((url) => /^blob:/i.test(url));
      const hasDrm = Boolean(video.mediaKeys) || Boolean(video.webkitKeys);
      const durationSeconds = Number.isFinite(video.duration) && video.duration > 0
        ? video.duration
        : null;

      videos.push({
        url: primary,
        urls,
        poster: video.poster ? absoluteUrl(video.poster) : null,
        title: titleForVideo(video),
        durationSeconds,
        width: Number.isFinite(video.videoWidth) ? video.videoWidth : 0,
        height: Number.isFinite(video.videoHeight) ? video.videoHeight : 0,
        hasDrm,
        isBlob,
        readyState: video.readyState || 0,
      });
    }
    return videos;
  }

  function collectResources() {
    const resources = [];
    try {
      const entries = performance.getEntriesByType("resource");
      const start = Math.max(0, entries.length - 400);
      for (let index = start; index < entries.length; index += 1) {
        const entry = entries[index];
        const url = entry && typeof entry.name === "string" ? entry.name : "";
        if (!/^https?:/i.test(url)) {
          continue;
        }
        const path = url.split(/[?#]/, 1)[0].toLowerCase();
        if (/\.(m3u8|m3u|mpd|mp4|m4v|webm|mkv|mov|avi|flv|ogv|3gp|mpg|mpeg)$/.test(path)) {
          // initiatorType distinguishes a real <video>/<audio> load from
          // fetch/XHR segment traffic pulled by an MSE player.
          const decoded = Number.isFinite(entry.decodedBodySize) ? entry.decodedBodySize : 0;
          const encoded = Number.isFinite(entry.encodedBodySize) ? entry.encodedBodySize : 0;
          const sizeBytes = decoded > 0 ? decoded : encoded > 0 ? encoded : null;
          resources.push({
            url,
            initiatorType: typeof entry.initiatorType === "string" ? entry.initiatorType : "",
            sizeBytes,
          });
        }
      }
    } catch {
      // Resource Timing may be unavailable on some privileged pages.
    }
    return resources;
  }

  function collectPagePlaylists() {
    // Find .m3u8 URLs embedded in HTML/JSON. Normalise the common escaping
    // schemes (\/, \u002F, \u0026, &amp;) before matching, like ShowMo.
    let html = "";
    try {
      html = document.documentElement ? document.documentElement.innerHTML : "";
    } catch {
      html = "";
    }
    if (!html) {
      return [];
    }
    // Avoid scanning pathologically huge documents; playlists usually live
    // near the top or in inline scripts within the first few megabytes.
    if (html.length > 4000000) {
      html = html.slice(0, 4000000);
    }
    const text = html
      .replace(/\\u002[fF]/g, "/")
      .replace(/\\u0026/gi, "&")
      .replace(/\\\//g, "/")
      .replace(/&amp;/g, "&")
      .replace(/&#38;/g, "&")
      .replace(/&#x2[fF];/g, "/")
      .replace(/&quot;/g, '"')
      .replace(/&#34;/g, '"')
      .replace(/\\"/g, '"');

    const found = [];
    const push = (value) => {
      if (typeof value !== "string" || /[{}]/.test(value)) {
        // Skip URL templates such as edge-hls.{cdnHost}/hls/{streamName}.
        return;
      }
      const absolute = absoluteUrl(value);
      if (!absolute || !/^https?:\/\//i.test(absolute) || /%7B|%7D/i.test(absolute)) {
        return;
      }
      // Skip health-check probes (for example edge-hls.<host>/ping.m3u8),
      // which return #EXTM3U but are not a room's stream.
      let probeName = "";
      try {
        probeName = decodeURIComponent(new URL(absolute).pathname.split("/").pop() || "");
      } catch {
        probeName = "";
      }
      if (/^(?:ping|health(?:check)?)\.m3u8$/i.test(probeName)) {
        return;
      }
      const cleaned = absolute.replace(/[),;]+$/, "");
      if (!found.includes(cleaned)) {
        found.push(cleaned);
      }
    };

    const patterns = [
      // Absolute URLs, e.g. in JSON or script text.
      /https?:\/\/[^\s"'<>]+?\.m3u8(?:\?[^\s"'<>]*)?/gi,
      // Protocol-relative and root-relative URLs in attributes/JSON values.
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

  function extractBalancedJsonAt(text, openIndex) {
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

    let id = "";
    if (typeof model.id === "string") {
      id = model.id.trim();
    } else if (typeof model.id === "number" && Number.isFinite(model.id)) {
      id = String(Math.trunc(model.id));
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

    const pickHttp = (...values) => {
      for (const value of values) {
        if (typeof value === "string" && /^https?:\/\//i.test(value.trim())) {
          return value.trim();
        }
      }
      return "";
    };

    return {
      source: "stripchat",
      modelId: id,
      streamName: typeof viewCam.streamName === "string" ? viewCam.streamName.trim() : "",
      username: typeof model.username === "string" ? model.username : "",
      name: typeof model.name === "string" ? model.name : "",
      isLive: model.isLive === true,
      status: typeof model.status === "string" ? model.status : "",
      hlsStreamHost: host,
      poster: pickHttp(
        model.avatarUrlThumb,
        model.previewUrlThumbBig,
        model.avatarUrl,
        model.previewUrl,
        model.previewUrlThumbSmall,
      ),
    };
  }

  function stripchatInfoMatchesLocation(info) {
    if (!info) {
      return false;
    }
    const username = typeof info.username === "string" ? info.username.trim().toLowerCase() : "";
    if (!username) {
      return true;
    }
    try {
      const pathname = typeof location.pathname === "string" ? location.pathname : "";
      if (!pathname) {
        return true;
      }
      const segments = pathname
        .split("/")
        .filter(Boolean)
        .map((segment) => {
          try {
            return decodeURIComponent(segment).toLowerCase();
          } catch {
            return segment.toLowerCase();
          }
        });
      return segments.includes(username);
    } catch {
      return true;
    }
  }

  function extractStripchatInfoFromText(text) {
    if (typeof text !== "string" || !text.includes("__PRELOADED_STATE__")) {
      return null;
    }
    const marker = /__PRELOADED_STATE__\s*=/g;
    let match;
    while ((match = marker.exec(text)) !== null) {
      const afterMarker = match.index + match[0].length;
      const braceIndex = text.indexOf("{", afterMarker);
      if (braceIndex < 0) {
        break;
      }
      if (text.slice(afterMarker, braceIndex).trim() !== "") {
        continue;
      }
      const stateText = extractBalancedJsonAt(text, braceIndex);
      if (!stateText) {
        continue;
      }
      try {
        const info = interpretStripchatState(JSON.parse(stateText));
        if (info) {
          return info;
        }
      } catch {
        // Not the real assignment; keep scanning.
      }
    }
    return null;
  }

  function extractStripchatInfo() {
    try {
      if (!/(^|\.)stripchat\.com$/i.test(location.hostname || "")) {
        return null;
      }
    } catch {
      return null;
    }

    try {
      for (const script of document.querySelectorAll("script")) {
        const text = script && typeof script.textContent === "string" ? script.textContent : "";
        if (!text.includes("__PRELOADED_STATE__")) {
          continue;
        }
        const info = extractStripchatInfoFromText(text);
        if (stripchatInfoMatchesLocation(info)) {
          return info;
        }
      }
    } catch {
      // Fall back to the serialized document below.
    }

    try {
      const html = document.documentElement ? document.documentElement.innerHTML : "";
      const info = extractStripchatInfoFromText(html);
      // StripChat keeps the previous room's state script during client-side
      // navigation; only report state whose username matches this URL.
      return stripchatInfoMatchesLocation(info) ? info : null;
    } catch {
      return null;
    }
  }

  browser.runtime.onMessage.addListener((message) => {
    if (!message || typeof message !== "object" || message.type !== "sidehos:scan") {
      return undefined;
    }

    const site = {};
    const stripchat = extractStripchatInfo();
    if (stripchat) {
      site.stripchat = stripchat;
    }

    return Promise.resolve({
      pageUrl: location.href,
      title: document.title || "",
      videos: collectVideos(),
      resources: collectResources(),
      playlists: collectPagePlaylists(),
      site,
    });
  });
})();
