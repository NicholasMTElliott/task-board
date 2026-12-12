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

// P3-3: POST /__script with a JSON array [{name, input}] makes the fake answer the next requests of a conversation with those
// tool calls, one per request, before the usual StructuredOutput answer. Stateless per conversation: the index is the number of
// tool_result blocks already in the messages, so parallel conversations do not interfere.
let script = [];

// P3-4: POST /__final with a JSON object sets the structured output of the closing StructuredOutput answer (for example one
// with a section_update); an empty object restores the default. {{from:N:REGEX}} placeholders are filled in scripted inputs,
// see fill() below.
const defaultFinal = { outcome: 'COMPLETE', detail: 'fake-anthropic answered' };
let finalOutput = defaultFinal;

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
  const input = JSON.stringify(finalOutput);
  return [
    start(model),
    ['content_block_start', { type: 'content_block_start', index: 0, content_block: { type: 'tool_use', id: 'toolu_fake', name, input: {} } }],
    ['content_block_delta', { type: 'content_block_delta', index: 0, delta: { type: 'input_json_delta', partial_json: input } }],
    ['content_block_stop', { type: 'content_block_stop', index: 0 }],
    ['message_delta', { type: 'message_delta', delta: { stop_reason: 'tool_use', stop_sequence: null }, usage: { output_tokens: 20 } }],
    ['message_stop', { type: 'message_stop' }],
  ];
}

// P3-4 (A10): the text of every tool_result in the conversation, in order (string content or the text blocks of an array).
function toolResultTexts(messages) {
  const texts = [];
  for (const m of messages) {
    if (!Array.isArray(m.content)) continue;
    for (const b of m.content) {
      if (!b || b.type !== 'tool_result') continue;
      if (typeof b.content === 'string') texts.push(b.content);
      else if (Array.isArray(b.content)) texts.push(b.content.map((c) => (c && typeof c.text === 'string' ? c.text : '')).join('\n'));
      else texts.push('');
    }
  }
  return texts;
}

// A string in a scripted input may hold {{from:N:REGEX}}: it is replaced by the first match of REGEX (its first capture group
// when there is one) in the text of the N-th earlier tool_result (0-based). No match leaves the literal "[no match]".
function fill(value, results) {
  if (typeof value === 'string') {
    return value.replace(/\{\{from:(\d+):(.+?)\}\}/gs, (_all, n, pattern) => {
      const text = results[Number(n)] ?? '';
      const m = new RegExp(pattern, 's').exec(text);
      return m ? (m[1] ?? m[0]) : '[no match]';
    });
  }
  if (Array.isArray(value)) return value.map((v) => fill(v, results));
  if (value && typeof value === 'object') return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, fill(v, results)]));
  return value;
}

function scriptedToolUse(model, index, call, results) {
  const input = JSON.stringify(fill(call.input ?? {}, results ?? []));
  return [
    start(model),
    ['content_block_start', { type: 'content_block_start', index: 0, content_block: { type: 'tool_use', id: `toolu_script_${index}`, name: call.name, input: {} } }],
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
    if (req.method === 'POST' && url.pathname === '/__script') {
      try { script = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch { script = []; }
      res.writeHead(200, { 'content-type': 'application/json' });
      return res.end('{}');
    }
    if (req.method === 'POST' && url.pathname === '/__final') {
      try {
        const parsed = JSON.parse(Buffer.concat(chunks).toString('utf8'));
        finalOutput = parsed && typeof parsed === 'object' && Object.keys(parsed).length > 0 ? parsed : defaultFinal;
      } catch { finalOutput = defaultFinal; }
      res.writeHead(200, { 'content-type': 'application/json' });
      return res.end('{}');
    }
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
    if (script.length > 0) {
      const results = messages.reduce((n, m) => n + (Array.isArray(m.content) ? m.content.filter((b) => b && b.type === 'tool_result').length : 0), 0);
      if (results < script.length) return sse(res, scriptedToolUse(model, results, script[results], toolResultTexts(messages)));
      const answered = messages.some((m) => m.role === 'assistant' && Array.isArray(m.content)
        && m.content.some((b) => b && b.type === 'tool_use' && /structuredoutput/i.test(b.name ?? '')));
      return sse(res, structured && !answered ? toolUseAnswer(model, structured) : textAnswer(model));
    }
    sse(res, structured && !hasToolResult ? toolUseAnswer(model, structured) : textAnswer(model));
  });
}).listen(8080, () => console.log('fake-anthropic listening on 8080'));
