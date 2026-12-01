/**
 * N&T (NeoDM) update endpoint.
 *
 * The release of record is `public/updates/version.json`, written by build-installer.ps1
 * next to the built MSI. The desktop client asks for a GitHub-style "latest release"
 * document, so the same JSON is served under those aliases, with asset URLs resolved
 * to absolute ones against the request host.
 *
 * Environment:
 *   MSI_URL  Public URL of the installer (R2 bucket, GitHub release asset, ...). The
 *            93 MB MSI is too large for Workers static assets, so when this is set,
 *            /updates/*.msi requests are redirected there.
 */

const RELEASE_DOCUMENT = "/updates/version.json";
const FEEDBACK_PATH = "/api/feedback";
const DEFAULT_WA_NUMBER = "201020516561";
const MAX_FEEDBACK_BODY_BYTES = 6 * 1024 * 1024;
const MAX_SCREENSHOT_BYTES = 4 * 1024 * 1024;
const UPDATE_ALIASES = new Set([
  "/api/update",
  "/version.json",
  "/repos/NovaKohai/N-T/releases/latest",
]);

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === FEEDBACK_PATH) {
      return handleFeedback(request, env);
    }

    if (UPDATE_ALIASES.has(url.pathname)) {
      if (request.method === "OPTIONS") {
        return new Response(null, {
          headers: {
            "access-control-allow-origin": "*",
            "access-control-allow-methods": "GET, HEAD, OPTIONS",
            "access-control-allow-headers": "*",
            "access-control-max-age": "86400",
          },
        });
      }
      return releaseDocument(url, env);
    }

    if (url.pathname.startsWith("/updates/") && url.pathname.toLowerCase().endsWith(".msi")) {
      if (env.MSI_URL) {
        return Response.redirect(env.MSI_URL, 302);
      }
      const rawFilename = url.pathname.split("/").pop() || "";
      let filename;
      try {
        filename = decodeURIComponent(rawFilename);
      } catch {
        return new Response("Bad request", { status: 400, headers: { "x-content-type-options": "nosniff" } });
      }
      if (!/^[A-Za-z0-9._&-]+\.msi$/i.test(filename) || filename.includes("..")) {
        return new Response("Bad request", { status: 400, headers: { "x-content-type-options": "nosniff" } });
      }
      const match = filename.match(/(?:Setup-)?(\d+\.\d+\.\d+)\.msi$/i);
      if (match) {
        // GitHub release assets replace '&' with '.' in uploaded filenames (e.g. N&T-Setup-*.msi -> N.T-Setup-*.msi)
        const ghFilename = encodeURIComponent(filename.replace(/&/g, "."));
        return Response.redirect(`https://github.com/NovaKohai/N-T/releases/download/v${encodeURIComponent(match[1])}/${ghFilename}`, 302);
      }
      if (/^(?:N&T|N\.T|NeoDM)-Setup\.msi$/i.test(filename) && env.ASSETS) {
        const metaResp = await env.ASSETS.fetch(new Request(new URL(RELEASE_DOCUMENT, url.origin)));
        if (metaResp.ok) {
          const meta = await metaResp.json();
          const tag = String(meta?.tag_name || "").replace(/^v/i, "");
          const msiAsset = Array.isArray(meta?.assets) ? meta.assets.find(a => typeof a?.name === "string" && /\.msi$/i.test(a.name)) : null;
          if (/^\d+\.\d+\.\d+$/.test(tag) && msiAsset?.name) {
            const ghName = encodeURIComponent(String(msiAsset.name).replace(/&/g, "."));
            return Response.redirect(`https://github.com/NovaKohai/N-T/releases/download/v${encodeURIComponent(tag)}/${ghName}`, 302);
          }
        }
      }
    }

    return env.ASSETS ? env.ASSETS.fetch(request) : new Response("Not found", { status: 404 });
  },
};

async function releaseDocument(url, env) {
  if (!env.ASSETS) {
    return new Response("No release has been published yet.", {
      status: 503,
      headers: { "access-control-allow-origin": "*" },
    });
  }

  const response = await env.ASSETS.fetch(new Request(new URL(RELEASE_DOCUMENT, url.origin)));
  if (!response.ok) {
    return new Response("No release has been published yet.", {
      status: 503,
      headers: { "access-control-allow-origin": "*" },
    });
  }

  const release = await response.json();
  for (const asset of release.assets ?? []) {
    if (asset.browser_download_url) {
      asset.browser_download_url = new URL(asset.browser_download_url, url.origin).href;
    }
  }

  return Response.json(release, {
    headers: {
      "cache-control": "public, max-age=60",
      "access-control-allow-origin": "*",
      "x-content-type-options": "nosniff",
      "referrer-policy": "strict-origin-when-cross-origin",
    },
  });
}

function jsonReply(body, status = 200) {
  return Response.json(body, {
    status,
    headers: {
      "access-control-allow-origin": "*",
      "access-control-allow-methods": "POST, OPTIONS",
      "access-control-allow-headers": "content-type",
      "x-content-type-options": "nosniff",
    },
  });
}

function decodeValidatedImage(base64Input, declaredMime) {
  if (!base64Input || typeof base64Input !== "string") return null;
  const cleaned = base64Input.replace(/^data:image\/[a-z0-9+.-]+;base64,/i, "").trim();
  if (!cleaned || cleaned.length > 5_600_000) return null;
  let binary;
  try {
    binary = atob(cleaned);
  } catch {
    return null;
  }
  if (binary.length === 0 || binary.length > MAX_SCREENSHOT_BYTES) return null;
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);

  const isPng = bytes.length >= 4 && bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4E && bytes[3] === 0x47;
  const isJpg = bytes.length >= 2 && bytes[0] === 0xFF && bytes[1] === 0xD8;
  if (!isPng && !isJpg) return null;

  const mime = isPng ? "image/png" : "image/jpeg";
  const ext = isPng ? "png" : "jpg";
  return { bytes, mime, ext, declaredMime };
}

async function handleFeedback(request, env) {
  if (request.method === "OPTIONS") {
    return new Response(null, {
      headers: {
        "access-control-allow-origin": "*",
        "access-control-allow-methods": "POST, OPTIONS",
        "access-control-allow-headers": "content-type",
        "access-control-max-age": "86400",
      },
    });
  }

  if (request.method !== "POST") {
    return jsonReply({ ok: false, error: "method_not_allowed" }, 405);
  }

  const contentLen = Number(request.headers.get("content-length") || "0");
  if (contentLen > MAX_FEEDBACK_BODY_BYTES) {
    return jsonReply({ ok: false, error: "payload_too_large" }, 413);
  }

  let rawText;
  try {
    rawText = await request.text();
  } catch {
    return jsonReply({ ok: false, error: "invalid_body" }, 400);
  }
  if (rawText.length > MAX_FEEDBACK_BODY_BYTES) {
    return jsonReply({ ok: false, error: "payload_too_large" }, 413);
  }

  let payload;
  try {
    payload = JSON.parse(rawText);
  } catch {
    return jsonReply({ ok: false, error: "invalid_json" }, 400);
  }
  if (!payload || typeof payload !== "object") {
    return jsonReply({ ok: false, error: "invalid_json" }, 400);
  }

  const category = String(payload.category || "Bug").slice(0, 64).trim();
  const message = String(payload.message || "").slice(0, 2000).trim();
  const errorSummary = String(payload.errorSummary || "").slice(0, 2500).trim();
  const appVersion = String(payload.appVersion || "unknown").slice(0, 32).trim();
  const osVersion = String(payload.osVersion || "").slice(0, 120).trim();
  if (!message && !errorSummary) {
    return jsonReply({ ok: false, error: "empty_report" }, 400);
  }

  let image = null;
  if (payload.screenshotBase64) {
    image = decodeValidatedImage(payload.screenshotBase64, payload.screenshotMime);
    if (!image) {
      return jsonReply({ ok: false, error: "invalid_screenshot" }, 400);
    }
  }

  const targetNumber = String(env.WA_TARGET_NUMBER || DEFAULT_WA_NUMBER).replace(/\D+/g, "") || DEFAULT_WA_NUMBER;
  const fullText = [
    `*N&T ${appVersion}* [${category}]`,
    osVersion ? `OS: ${osVersion}` : "",
    message,
    errorSummary ? `\n--- Diagnostics ---\n${errorSummary}` : "",
  ].filter(Boolean).join("\n");
  const caption = fullText.length > 1000 ? fullText.slice(0, 997) + "…" : fullText;

  // Route 1: Meta WhatsApp Cloud API (secrets stored cleanly in Worker Secrets)
  if (env.WA_ACCESS_TOKEN && env.WA_PHONE_NUMBER_ID) {
    const graphBase = `https://graph.facebook.com/v21.0/${encodeURIComponent(String(env.WA_PHONE_NUMBER_ID))}`;
    const authHeaders = { authorization: `Bearer ${env.WA_ACCESS_TOKEN}` };
    try {
      let mediaId = null;
      if (image) {
        const form = new FormData();
        form.append("messaging_product", "whatsapp");
        form.append("type", image.mime);
        form.append("file", new Blob([image.bytes], { type: image.mime }), `nt-bug.${image.ext}`);
        const mediaResp = await fetch(`${graphBase}/media`, { method: "POST", headers: authHeaders, body: form });
        if (!mediaResp.ok) {
          return jsonReply({ ok: false, error: "whatsapp_media_failed", status: mediaResp.status }, 502);
        }
        const mediaJson = await mediaResp.json();
        mediaId = mediaJson?.id || null;
      }

      let msgBody;
      if (env.WA_TEMPLATE_NAME) {
        const components = [];
        if (mediaId) {
          components.push({ type: "header", parameters: [{ type: "image", image: { id: mediaId } }] });
        }
        components.push({ type: "body", parameters: [{ type: "text", text: caption }] });
        msgBody = {
          messaging_product: "whatsapp",
          to: targetNumber,
          type: "template",
          template: {
            name: String(env.WA_TEMPLATE_NAME),
            language: { code: String(env.WA_TEMPLATE_LANG || "en_US") },
            components,
          },
        };
      } else if (mediaId) {
        msgBody = {
          messaging_product: "whatsapp",
          to: targetNumber,
          type: "image",
          image: { id: mediaId, caption },
        };
      } else {
        msgBody = {
          messaging_product: "whatsapp",
          to: targetNumber,
          type: "text",
          text: { body: fullText.slice(0, 4000) },
        };
      }

      const sendResp = await fetch(`${graphBase}/messages`, {
        method: "POST",
        headers: { ...authHeaders, "content-type": "application/json" },
        body: JSON.stringify(msgBody),
      });
      if (!sendResp.ok) {
        return jsonReply({ ok: false, error: "whatsapp_send_failed", status: sendResp.status }, 502);
      }
      return jsonReply({ ok: true, delivered: true, provider: "whatsapp_cloud" }, 200);
    } catch {
      return jsonReply({ ok: false, error: "whatsapp_gateway_exception" }, 502);
    }
  }

  // Route 2: Generic HTTPS WhatsApp relay webhook (Ultramsg / GreenAPI / Twilio / n8n)
  if (env.FEEDBACK_WEBHOOK_URL && /^https:\/\//i.test(String(env.FEEDBACK_WEBHOOK_URL))) {
    try {
      const hookHeaders = { "content-type": "application/json" };
      if (env.FEEDBACK_WEBHOOK_SECRET) {
        hookHeaders.authorization = `Bearer ${env.FEEDBACK_WEBHOOK_SECRET}`;
      }
      const hookResp = await fetch(String(env.FEEDBACK_WEBHOOK_URL), {
        method: "POST",
        headers: hookHeaders,
        body: JSON.stringify({
          to: targetNumber,
          category,
          appVersion,
          osVersion,
          message,
          errorSummary,
          caption,
          screenshotMime: image?.mime || null,
          screenshotBase64: image ? String(payload.screenshotBase64) : null,
          receivedAt: new Date().toISOString(),
        }),
      });
      if (!hookResp.ok) {
        return jsonReply({ ok: false, error: "webhook_failed", status: hookResp.status }, 502);
      }
      return jsonReply({ ok: true, delivered: true, provider: "webhook" }, 200);
    } catch {
      return jsonReply({ ok: false, error: "webhook_exception" }, 502);
    }
  }

  return jsonReply({
    ok: false,
    configured: false,
    error: "feedback_not_configured",
    message: "Direct WhatsApp relay is not configured on the Worker yet.",
  }, 503);
}
