// A stand-in for the open web and for SearXNG, used by ToolStackTests (P3-3). Not product code.
// Port 80  = the "origin" the web reader fetches (host origin.example.test through a network alias):
//   /robots.txt, /page (HTML with links), /page2 (plain text), /private/secret (robots disallows it).
// Port 8080 = the fake SearXNG: /healthz, /search?q=... (JSON), and GET /__seen = what port 80 saw (method, path, user-agent).
'use strict';
const http = require('node:http');

const seen = [];

http.createServer((req, res) => {
  seen.push({ method: req.method, path: req.url, ua: req.headers['user-agent'] ?? null, hasCookie: 'cookie' in req.headers, hasAuth: 'authorization' in req.headers });
  const send = (status, type, body) => { res.writeHead(status, { 'content-type': type }); res.end(body); };
  switch (req.url) {
    case '/robots.txt': return send(200, 'text/plain', 'User-agent: *\nDisallow: /private\n');
    case '/page': return send(200, 'text/html; charset=utf-8',
      '<html><head><title>Origin page</title><style>p{}</style></head><body><h1>Origin page</h1><p>The audit log lives in <b>one</b> table.</p>' +
      '<a href="/page2">second page</a> <a href="/private/secret">private</a><script>alert(1)</script></body></html>');
    case '/page2': return send(200, 'text/plain', 'Second page: rows are append-only.');
    case '/private/secret': return send(200, 'text/plain', 'must never be fetched');
    default: return send(404, 'text/plain', 'not found');
  }
}).listen(80);

http.createServer((req, res) => {
  const url = new URL(req.url, 'http://fake');
  if (url.pathname === '/healthz') { res.writeHead(200); return res.end('ok'); }
  if (url.pathname === '/__seen') { res.writeHead(200, { 'content-type': 'application/json' }); return res.end(JSON.stringify(seen)); }
  if (url.pathname === '/search') {
    res.writeHead(200, { 'content-type': 'application/json' });
    return res.end(JSON.stringify({
      query: url.searchParams.get('q'),
      results: [
        { url: 'http://origin.example.test/page2', title: 'Second page', content: 'Rows are append-only.', engine: 'fake' },
        { url: 'javascript:alert(1)', title: 'bad', content: 'x', engine: 'fake' },
      ],
    }));
  }
  res.writeHead(404); res.end('{}');
}).listen(8080, () => console.log('fake-origin listening on 80 and 8080'));
