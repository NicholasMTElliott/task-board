// A stand-in for the egress proxy that only records (P3-3 ToolStackTests). Not product code.
// Answers 403 to every proxied request and to every CONNECT, and lists what it was asked for at GET /__seen
// (an origin-form request, i.e. a plain request to this server, not a proxied one).
'use strict';
const http = require('node:http');

const seen = [];

const server = http.createServer((req, res) => {
  if (req.url === '/__seen') {
    res.writeHead(200, { 'content-type': 'application/json' });
    return res.end(JSON.stringify(seen));
  }
  seen.push({ method: req.method, target: req.url, host: req.headers.host ?? null });
  res.writeHead(403, { 'content-type': 'text/plain' });
  res.end('denied by the recording proxy');
});

server.on('connect', (req, socket) => {
  seen.push({ method: 'CONNECT', target: req.url });
  socket.end('HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n');
});

server.listen(3128, () => console.log('recording proxy on 3128'));
