// A tiny stand-in for api.anthropic.com, used by AgentIsolationTests (P3-b, A6). Not product code.
// POST /v1/messages (any query) answers with a server-sent-event stream:
//   - when the request carries a StructuredOutput tool and no tool_result yet: a StructuredOutput tool_use
//     {"outcome":"COMPLETE","detail":"fake-anthropic answered"};
//   - otherwise a short text answer that ends the turn.
// Every request is recorded; GET /__seen returns them as JSON (top-level body keys, tool names, header NAMES and the
// two header values the test asserts on: authorization and anthropic-beta). Bodies and prompts are not kept.
'use strict';
const http = require('node:http');

const seen = [];

function sse(res, events) {
  res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-cache', 'request-id': 'req_fake' });
  for (const [name, data] of events) res.write(`event: ${name}\ndata: ${JSON.stringify(data)}\n\n`);
  res.end();
}

const usage = { input_tokens: 10, output_tokens: 1 };

function start(model) {
  return ['message_start', { type: 'message_start', message: { id: 'msg_fake', type: 'message', role: 'assistant', model, content: [], stop_reason: null, stop_sequence: null, usage } }];
}

function toolUseAnswer(model, name) {
  const input = JSON.stringify({ outcome: 'COMPLETE', detail: 'fake-anthropic answered' });
  return [
    start(model),
    ['content_block_start', { type: 'content_block_start', index: 0, content_block: { type: 'tool_use', id: 'toolu_fake', name, input: {} } }],
    ['content_block_delta', { type: 'content_block_delta', index: 0, delta: { type: 'input_json_delta', partial_json: input } }],
    ['content_block_stop', { type: 'content_block_stop', index: 0 }],
    ['message_delta', { type: 'message_delta', delta: { stop_reason: 'tool_use', stop_sequence: null }, usage: { output_tokens: 20 } }],
    ['message_stop', { type: 'message_stop' }],
  ];
}

function textAnswer(model) {
  return [
    start(model),
    ['content_block_start', { type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } }],
    ['content_block_delta', { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: 'done' } }],
    ['content_block_stop', { type: 'content_block_stop', index: 0 }],
    ['message_delta', { type: 'message_delta', delta: { stop_reason: 'end_turn', stop_sequence: null }, usage: { output_tokens: 2 } }],
    ['message_stop', { type: 'message_stop' }],
  ];
}

http.createServer((req, res) => {
  if (req.method === 'GET' && req.url === '/__seen') {
    res.writeHead(200, { 'content-type': 'application/json' });
    return res.end(JSON.stringify(seen));
  }
  const chunks = [];
  req.on('data', (c) => chunks.push(c));
  req.on('end', () => {
    const url = new URL(req.url, 'http://fake');
    if (req.method !== 'POST' || url.pathname !== '/v1/messages') {
      seen.push({ method: req.method, path: url.pathname, unexpected: true });
      res.writeHead(404);
      return res.end('{}');
    }
    let body = {};
    try { body = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch { /* recorded as empty */ }
    const tools = Array.isArray(body.tools) ? body.tools.map((t) => t.name) : [];
    const messages = Array.isArray(body.messages) ? body.messages : [];
    const hasToolResult = messages.some((m) => Array.isArray(m.content) && m.content.some((b) => b && b.type === 'tool_result'));
    seen.push({
      method: req.method,
      path: url.pathname,
      query: url.search,
      keys: Object.keys(body).sort(),
      tools,
      headerNames: Object.keys(req.headers).sort(),
      authorization: req.headers['authorization'] ?? null,
      beta: req.headers['anthropic-beta'] ?? null,
    });
    const structured = tools.find((n) => /structuredoutput/i.test(n));
    const model = body.model ?? 'claude-fake';
    sse(res, structured && !hasToolResult ? toolUseAnswer(model, structured) : textAnswer(model));
  });
}).listen(8080, () => console.log('fake-anthropic listening on 8080'));
