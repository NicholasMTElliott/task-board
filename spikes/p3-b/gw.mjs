// Spike 3b.0(1): minimal model gateway. Not product code.
// The agent sends Authorization: Bearer <RUN_TOKEN>; we check it, replace it with the real
// CLAUDE_CODE_OAUTH_TOKEN (from --env-file, never logged) and forward to api.anthropic.com.
// Logs method, path, header NAMES, beta header value, body shape (model, tool types, mcp_servers).
import http from 'node:http';
import https from 'node:https';

const REAL = process.env.CLAUDE_CODE_OAUTH_TOKEN;
const RUN = process.env.RUN_TOKEN;
const ALLOW = new Set(['/v1/messages', '/v1/messages/count_tokens']);
const REFUSED_TOOL = /^(web_search|web_fetch|code_execution|computer|bash_|text_editor_)/;
if (!REAL || !RUN) { console.error('missing REAL or RUN token env'); process.exit(1); }

const log = (o) => console.log(JSON.stringify({ t: new Date().toISOString(), ...o }));

http.createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    const body = Buffer.concat(chunks);
    const url = new URL(req.url, 'http://gw');
    const entry = { method: req.method, path: url.pathname, query: url.search, headers: Object.keys(req.headers).sort(),
      beta: req.headers['anthropic-beta'] ?? null, ua: req.headers['user-agent'] ?? null, bytes: body.length };
    const auth = req.headers['authorization'] ?? '';
    const xkey = req.headers['x-api-key'] ?? '';
    entry.auth = auth === `Bearer ${RUN}` ? 'run-token' : (auth ? 'other-bearer' : (xkey ? 'x-api-key' : 'none'));
    let parsed = null;
    if (body.length && (req.headers['content-type'] ?? '').includes('json')) {
      try { parsed = JSON.parse(body.toString('utf8')); } catch { entry.json = 'invalid'; }
    }
    if (parsed && typeof parsed === 'object') {
      entry.model = parsed.model ?? null;
      entry.keys = Object.keys(parsed).sort();
      entry.toolTypes = Array.isArray(parsed.tools) ? [...new Set(parsed.tools.map((t) => t.type ?? 'custom'))] : null;
      entry.toolNames = Array.isArray(parsed.tools) ? parsed.tools.map((t) => t.name).slice(0, 60) : null;
      entry.mcpServers = parsed.mcp_servers !== undefined;
      // Capture pass: nested keys of every non-message field, and every content block type.
      entry.nested = {};
      for (const [k, v] of Object.entries(parsed)) {
        if (k === 'messages' || k === 'tools' || k === 'system') continue;
        if (v && typeof v === 'object') entry.nested[k] = JSON.stringify(v).slice(0, 300);
        else entry.nested[k] = v;
      }
      const blockTypes = new Set();
      const walk = (blocks) => { if (!Array.isArray(blocks)) return; for (const b of blocks) { if (!b || typeof b !== 'object') continue; blockTypes.add(b.type + (b.source ? `:${b.source.type}` : '')); if (Array.isArray(b.content)) walk(b.content); } };
      walk(parsed.system);
      for (const m of parsed.messages ?? []) walk(typeof m.content === 'string' ? [{ type: 'string' }] : m.content);
      entry.blockTypes = [...blockTypes];
      entry.toolKeys = Array.isArray(parsed.tools) ? [...new Set(parsed.tools.flatMap((t) => Object.keys(t)))] : null;
    }
    if (!ALLOW.has(url.pathname) || req.method !== 'POST') { log({ ...entry, verdict: 'refused-path' }); res.writeHead(404); return res.end('{"error":"not allowed"}'); }
    if (entry.auth !== 'run-token') { log({ ...entry, verdict: 'refused-auth' }); res.writeHead(401); return res.end('{"error":"bad token"}'); }
    const badTool = (entry.toolTypes ?? []).find((t) => REFUSED_TOOL.test(t));
    if (badTool || entry.mcpServers) { log({ ...entry, verdict: 'refused-body', badTool }); res.writeHead(403); return res.end('{"error":"server tools not allowed"}'); }
    const headers = { ...req.headers };
    delete headers['host']; delete headers['authorization']; delete headers['x-api-key'];
    headers['authorization'] = `Bearer ${REAL}`;
    headers['content-length'] = String(body.length);
    const up = https.request({ host: 'api.anthropic.com', port: 443, method: req.method, path: url.pathname + url.search, headers }, (ur) => {
      log({ ...entry, verdict: 'forwarded', status: ur.statusCode, ctype: ur.headers['content-type'] ?? null });
      const h = { ...ur.headers }; delete h['content-length'];
      res.writeHead(ur.statusCode, h);
      ur.pipe(res);
    });
    up.on('error', (e) => { log({ ...entry, verdict: 'upstream-error', err: e.code ?? 'error' }); res.writeHead(502); res.end(); });
    up.end(body);
  });
}).listen(8080, () => log({ msg: 'gw listening 8080' }));
