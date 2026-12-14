const feed = "https://github.com/tswxyp/Codex-Tracker/releases/latest/download/releases.win-x64.json";
const stableVersion = /^(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})$/;

async function latestVersion() {
  const response = await fetch(feed, {
    headers: { "User-Agent": "Codex-Tracker-Update-Cache" },
    signal: AbortSignal.timeout(15000),
  });
  if (!response.ok || !response.body) throw new Error("Release feed unavailable");
  const decoder = new TextDecoder();
  let size = 0;
  let text = "";
  for await (const chunk of response.body) {
    size += chunk.byteLength;
    if (size > 65536) throw new Error("Release feed too large");
    text += decoder.decode(chunk, { stream: true });
  }
  const assets = JSON.parse(text + decoder.decode()).Assets;
  const full = assets.filter(asset => asset.Type === "Full");
  const version = full[0]?.Version;
  if (full.length !== 1 || typeof version !== "string" || !stableVersion.test(version) ||
      full[0].PackageId !== "CodexTrackerDesktop" ||
      full[0].FileName !== `CodexTrackerDesktop-${version}-win-x64-full.nupkg` ||
      !/^[a-f0-9]{64}$/i.test(full[0].SHA256)) throw new Error("Invalid stable release");
  return version;
}

// The public trigger cannot supply a version, a download URL or a GitHub credential.
// Claim a single refresh globally before contacting the fixed GitHub release feed.
async function refresh(db) {
  const claim = await db.prepare(`
    UPDATE stable SET last_attempt=unixepoch()
    WHERE id=1 AND last_attempt<=unixepoch()-60 RETURNING last_attempt
  `).first();
  if (!claim) return null;
  const version = await latestVersion();
  await db.prepare(`
    UPDATE stable SET version=?, checked_at=unixepoch()
    WHERE id=1 AND last_attempt=?
  `).bind(version, claim.last_attempt).run();
  return version;
}

async function readVersion(request, db, ctx) {
  const cache = caches.default;
  const key = new Request(request.url);
  let response = await cache.match(key);
  if (!response) {
    const row = await db.prepare(`
      SELECT version FROM stable WHERE id=1 AND checked_at>=unixepoch()-86400
    `).first();
    if (!row?.version) return new Response(null, { status: 503 });
    response = Response.json({ version: row.version }, { headers: {
      "Cache-Control": "public, max-age=60",
      "ETag": `"v${row.version}"`,
    }});
    ctx.waitUntil(cache.put(key, response.clone()));
  }
  const etag = response.headers.get("ETag");
  const tags = request.headers.get("If-None-Match")?.split(",") ?? [];
  if (etag && tags.some(tag => tag.trim().replace(/^W\//, "") === etag || tag.trim() === "*")) {
    return new Response(null, { status: 304, headers: { ETag: etag, "Cache-Control": "public, max-age=60" } });
  }
  return response;
}

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);
    if (url.search) return new Response(null, { status: 404 });
    if (request.method === "GET" && url.pathname === "/v1/latest") {
      return readVersion(request, env.DB, ctx);
    }
    if (request.method === "POST" && url.pathname === "/v1/refresh") {
      try {
        const version = await refresh(env.DB);
        if (!version) return new Response(null, { status: 429, headers: { "Retry-After": "60" } });
        return Response.json({ version }, { headers: { "Cache-Control": "no-store" } });
      } catch (error) {
        return new Response(null, { status: 502 });
      }
    }
    return new Response(null, { status: 404 });
  },
  async scheduled(event, env) {
    await refresh(env.DB);
  },
};
