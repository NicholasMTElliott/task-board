// Spike: minimal stateless MCP server over streamable HTTP (JSON responses, no SSE). Not product code.
// Logs every JSON-RPC method and whether the Authorization header carried the expected token.
import http from 'node:http';

const EXPECT = process.env.EXPECT_TOKEN ?? '';
const log = (o) => console.log(JSON.stringify({ t: new Date().toISOString(), ...o }));
const tools = [
  { name: 'web_search', description: 'Search the web.', inputSchema: { type: 'object', properties: { query: { type: 'string' } }, required: ['query'] } },
  { name: 'web_fetch', description: 'Fetch a URL seen in results.', inputSchema: { type: 'object', properties: { url: { type: 'string' } }, required: ['url'] } },
];

http.createServer((req, res) => {
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    const auth = req.headers['authorization'] ?? '';
    const authOk = auth === `Bearer ${EXPECT}`;
    let msg = null;
    try { msg = chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : null; } catch { /* ignore */ }
    const batch = Array.isArray(msg) ? msg : (msg ? [msg] : []);
    log({ method: req.method, path: req.url, authOk, authShape: auth ? auth.slice(0, 12) + '…' : 'none', accept: req.headers['accept'] ?? null, rpc: batch.map((m) => m.method ?? 'response'), proto: req.headers['mcp-protocol-version'] ?? null });
    if (req.method !== 'POST' || req.url !== '/mcp') { res.writeHead(405); return res.end(); }
    if (!authOk) { res.writeHead(401, { 'content-type': 'application/json' }); return res.end('{"error":"unauthorized"}'); }
    const out = [];
    for (const m of batch) {
      if (m.id === undefined) continue; // notification
      if (m.method === 'initialize') out.push({ jsonrpc: '2.0', id: m.id, result: { protocolVersion: m.params?.protocolVersion ?? '2025-03-26', capabilities: { tools: {} }, serverInfo: { name: 'aiboard-tools-spike', version: '0' } } });
      else if (m.method === 'tools/list') out.push({ jsonrpc: '2.0', id: m.id, result: { tools } });
      else if (m.method === 'tools/call') out.push({ jsonrpc: '2.0', id: m.id, result: { content: [{ type: 'text', text: `called ${m.params?.name}` }] } });
      else if (m.method === 'ping') out.push({ jsonrpc: '2.0', id: m.id, result: {} });
      else out.push({ jsonrpc: '2.0', id: m.id, error: { code: -32601, message: 'method not found' } });
    }
    if (!out.length) { res.writeHead(202); return res.end(); }
    res.writeHead(200, { 'content-type': 'application/json' });
    res.end(JSON.stringify(Array.isArray(msg) ? out : out[0]));
  });
}).listen(8080, () => log({ msg: 'mcp spike listening 8080' }));
