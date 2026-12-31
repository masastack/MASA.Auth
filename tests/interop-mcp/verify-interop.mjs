// Official MCP TypeScript SDK end-to-end check for MASA.Auth Admin /mcp.
// Usage:
//   npm install
//   node verify-interop.mjs
// Env:
//   MCP_URL                Admin MCP endpoint, default https://localhost:18102/mcp
//   MCP_INTEROP_TOKEN      Stored access token mode (skips PKCE browser flow)
//   MCP_INTEROP_CLIENT_ID  Pre-registered Native/Public PKCE client id (full flow)
//   MCP_INTEROP_CLIENT_SECRET  Optional confidential client secret
//   MCP_INTEROP_REDIRECT_URI   Default http://127.0.0.1:18923/callback (must be registered)
//   MCP_INTEROP_SCOPE      Default "mcp.auth.user.read mcp.auth.role.read mcp.auth.permission.read"
//   MCP_INTEROP_TOOL       Tool to call, default search_users
//   MCP_INTEROP_NO_OPEN=1  Do not auto-open a browser (print URL instead)
//   NODE_TLS_REJECT_UNAUTHORIZED=0  Only for local self-signed HTTPS

import http from "node:http";
import { randomBytes, createHash } from "node:crypto";
import { spawn } from "node:child_process";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";

const MCP_URL = process.env.MCP_URL || "https://localhost:18102/mcp";
const SCOPE = process.env.MCP_INTEROP_SCOPE || "mcp.auth.user.read mcp.auth.role.read mcp.auth.permission.read";
const TOOL = process.env.MCP_INTEROP_TOOL || "search_users";
const REDIRECT_URI = process.env.MCP_INTEROP_REDIRECT_URI || "http://127.0.0.1:18923/callback";

function fail(message) {
  console.error("[FAIL] " + message);
  process.exit(1);
}
function pass(message, detail = "") {
  console.log("[PASS] " + message + (detail ? " (" + detail + ")" : ""));
}
function base64url(buf) {
  return Buffer.from(buf).toString("base64url");
}

async function discover() {
  // 1) Unauthenticated /mcp must challenge with resource_metadata (RFC 9728)
  const challenge = await fetch(MCP_URL, {
    method: "POST",
    headers: { "content-type": "application/json", accept: "application/json, text/event-stream" },
    body: JSON.stringify({
      jsonrpc: "2.0", id: 1, method: "initialize",
      params: { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "interop-probe", version: "1" } }
    })
  });
  if (challenge.status !== 401) fail(`unauthenticated /mcp expected 401 but got ${challenge.status}`);
  const www = challenge.headers.get("www-authenticate") || "";
  const match = /resource_metadata="?([^",\s]+)"?/.exec(www);
  if (!match) fail("WWW-Authenticate missing resource_metadata: " + www);
  pass("unauthenticated /mcp returns 401 with resource_metadata", www);

  const prmUrl = new URL(match[1], MCP_URL).toString();
  const prmRes = await fetch(prmUrl);
  if (!prmRes.ok) fail(`PRM fetch failed: HTTP ${prmRes.status}`);
  const prm = await prmRes.json();
  if (!prm.resource || !Array.isArray(prm.authorization_servers) || prm.authorization_servers.length === 0) {
    fail("PRM missing resource/authorization_servers");
  }
  const requiredScopes = ["mcp.auth.user.read", "mcp.auth.role.read", "mcp.auth.permission.read"];
  for (const s of requiredScopes) {
    if (!(prm.scopes_supported || []).includes(s)) fail(`PRM scopes_supported missing ${s}`);
  }
  pass("PRM discovered", `resource=${prm.resource}, scopes=${(prm.scopes_supported || []).join(",")}`);

  const issuerBase = prm.authorization_servers[0].replace(/\/$/, "");
  const asRes = await fetch(`${issuerBase}/.well-known/oauth-authorization-server`);
  if (!asRes.ok) fail(`AS metadata fetch failed: HTTP ${asRes.status}`);
  const asMeta = await asRes.json();
  if (!asMeta.authorization_endpoint || !asMeta.token_endpoint) fail("AS metadata missing endpoints");
  if (!(asMeta.code_challenge_methods_supported || []).includes("S256")) fail("AS metadata missing S256 PKCE");
  if (asMeta.client_id_metadata_document_supported !== true) fail("AS metadata missing client_id_metadata_document_supported");
  if (asMeta.authorization_response_iss_parameter_supported !== true) fail("AS metadata missing RFC 9207 iss support");
  pass("AS metadata discovered", `issuer=${asMeta.issuer}, token=${asMeta.token_endpoint}`);
  return { prm, asMeta };
}

async function pkceToken(prm, asMeta) {
  const clientId = process.env.MCP_INTEROP_CLIENT_ID;
  const clientSecret = process.env.MCP_INTEROP_CLIENT_SECRET || "";
  if (!clientId) fail("MCP_INTEROP_TOKEN not set and MCP_INTEROP_CLIENT_ID missing");
  const verifier = base64url(randomBytes(32));
  const challenge = base64url(createHash("sha256").update(verifier).digest());
  const state = base64url(randomBytes(16));
  const redirect = new URL(REDIRECT_URI);
  let resolveCode;
  let rejectCode;
  const codePromise = new Promise((res, rej) => { resolveCode = res; rejectCode = rej; });

  const server = http.createServer((req, res) => {
    const url = new URL(req.url, REDIRECT_URI);
    if (url.pathname !== redirect.pathname) { res.writeHead(404).end(); return; }
    const code = url.searchParams.get("code");
    const err = url.searchParams.get("error");
    res.writeHead(200, { "content-type": "text/plain; charset=utf-8" });
    res.end(code ? "MASA Auth MCP interop: authorization code received, you can close this tab." : `Authorization failed: ${err || "no code"}`);
    if (code) resolveCode(code); else rejectCode(new Error(`authorization failed: ${err || "no code"}`));
  });
  await new Promise((resolve) => server.listen(Number(redirect.port), redirect.hostname, resolve));

  const authorizeUrl = new URL(asMeta.authorization_endpoint);
  authorizeUrl.searchParams.set("client_id", clientId);
  authorizeUrl.searchParams.set("redirect_uri", REDIRECT_URI);
  authorizeUrl.searchParams.set("response_type", "code");
  authorizeUrl.searchParams.set("scope", SCOPE);
  authorizeUrl.searchParams.set("resource", prm.resource);
  authorizeUrl.searchParams.set("code_challenge", challenge);
  authorizeUrl.searchParams.set("code_challenge_method", "S256");
  authorizeUrl.searchParams.set("state", state);
  console.log("\nOpen this URL in a browser, complete SSO login + consent, then wait for callback:\n" + authorizeUrl + "\n");
  if (!process.env.MCP_INTEROP_NO_OPEN) {
    const openCmd = process.platform === "win32" ? "cmd" : process.platform === "darwin" ? "open" : "xdg-open";
    const args = process.platform === "win32" ? ["/c", "start", "", authorizeUrl.toString()] : [authorizeUrl.toString()];
    try { spawn(openCmd, args, { stdio: "ignore", detached: true }).unref(); } catch { /* print URL only */ }
  }

  const timeout = new Promise((_, rej) => setTimeout(() => rej(new Error("authorization callback timeout (300s)")), 300000));
  let code;
  try {
    code = await Promise.race([codePromise, timeout]);
  } finally {
    server.close();
  }

  const form = new URLSearchParams({
    grant_type: "authorization_code",
    code,
    redirect_uri: REDIRECT_URI,
    client_id: clientId,
    code_verifier: verifier,
    resource: prm.resource
  });
  const headers = { "content-type": "application/x-www-form-urlencoded", accept: "application/json" };
  if (clientSecret) headers.authorization = "Basic " + Buffer.from(`${clientId}:${clientSecret}`).toString("base64");
  const tokenRes = await fetch(asMeta.token_endpoint, { method: "POST", headers, body: form });
  const bodyText = await tokenRes.text();
  if (!tokenRes.ok) fail(`token exchange failed: HTTP ${tokenRes.status} ${bodyText}`);
  const token = JSON.parse(bodyText);
  if (!token.access_token) fail("token response missing access_token");
  if (token.token_type !== "Bearer") fail(`unexpected token_type ${token.token_type}`);
  pass("PKCE authorization_code token acquired", `scope=${token.scope || ""}`);
  return token.access_token;
}

async function runMcp(token) {
  const client = new Client({ name: "masa-auth-interop-verify", version: "1.0.0" });
  const transport = new StreamableHTTPClientTransport(new URL(MCP_URL), {
    requestInit: { headers: { Authorization: `Bearer ${token}` } }
  });
  await client.connect(transport);
  pass("official SDK connected via StreamableHTTPClientTransport");

  const tools = await client.listTools();
  const names = new Set((tools.tools || []).map((t) => t.name));
  const expected = ["search_users", "get_user_profile", "get_user_roles", "search_roles", "get_role_detail", "get_role_users", "check_user_permission", "get_user_app_permissions", "get_user_menus"];
  const missing = expected.filter((n) => !names.has(n));
  if (missing.length > 0 || names.size !== expected.length) fail(`tools/list mismatch, missing=${missing.join(",")} count=${names.size}`);
  pass("tools/list returned all 9 read-only tools");

  let result;
  try {
    result = await client.callTool({ name: TOOL, arguments: TOOL === "search_users" ? { page: 1, pageSize: 5 } : {} });
  } catch (error) {
    fail(`tools/call ${TOOL} transport error: ${error?.message || error}`);
  }
  if (result.isError) {
    fail(`tools/call ${TOOL} returned isError=true: ${JSON.stringify(result.content)}`);
  }
  pass(`tools/call ${TOOL} succeeded via official SDK`);
  await client.close();
}

async function main() {
  const { prm, asMeta } = await discover();
  const token = process.env.MCP_INTEROP_TOKEN || await pkceToken(prm, asMeta);
  await runMcp(token);
  console.log("\nInterop verification finished successfully.");
}

main().catch((error) => fail(error?.stack || String(error)));
