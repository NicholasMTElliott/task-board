# 0.4 Egress proxy — results

Run: 2026-12-07 15:03 · image `curlimages/curl:latest` · hardened flags (non-root, cap-drop ALL, read-only, internal network)

| Case | Expect | Got | Result | curl output |
|---|---|---|---|---|
| Direct internet, no proxy | blocked | blocked | **PASS** | `curl: (6) Could not resolve host: example.com 000` |
| Non-allowlisted domain via proxy | blocked | blocked | **PASS** | `curl: (7) CONNECT tunnel failed, response 403 000` |
| Paste-site exfil via proxy | blocked | blocked | **PASS** | `curl: (7) CONNECT tunnel failed, response 403 000` |
| Host gateway via proxy | blocked | blocked | **PASS** | `403` |
| Anthropic API via proxy | reached | reached | **PASS** | `401` |
| OpenAI API via proxy | reached | reached | **PASS** | `401` |
| ChatGPT backend via proxy | reached | reached | **PASS** | `200` |

Proxy decisions (squid access.log):

```
07/Dec/2026:20:03:28 +0000 172.25.0.3 TCP_DENIED/403 CONNECT example.com:443
07/Dec/2026:20:03:29 +0000 172.25.0.3 TCP_DENIED/403 CONNECT pastebin.com:443
07/Dec/2026:20:03:30 +0000 172.25.0.3 TCP_DENIED/403 GET http://host.docker.internal:8080/
07/Dec/2026:20:03:31 +0000 172.25.0.3 TCP_TUNNEL/200 CONNECT api.anthropic.com:443
07/Dec/2026:20:03:33 +0000 172.25.0.3 TCP_TUNNEL/200 CONNECT api.openai.com:443
07/Dec/2026:20:03:34 +0000 172.25.0.3 TCP_TUNNEL/200 CONNECT chatgpt.com:443
```
