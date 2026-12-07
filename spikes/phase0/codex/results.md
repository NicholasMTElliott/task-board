# 0.3 Codex per-worker writable auth — results

Run: 2026-12-07 16:29 · image `aiboard-codex-sandbox:spike` · volume `aiboard-codex-auth-w1` · via egress proxy

| Check | Result | Detail |
|---|---|---|
| Run 1 | **PASS** | exit 0 · final: 'OK run1' |
| Fresh container, same volume, no re-login | **PASS** | exit 0 · final: 'OK fresh-container' |
| auth.json state (hash · last_refresh · mode) | info | before `9052f729f44e 2026-12-07T21:28:11.084253663Z chatgpt` · after `9052f729f44e 2026-12-07T21:28:11.084253663Z chatgpt` |

Refresh write-back: re-run after ~8 days (or after a 401) and confirm the hash and last_refresh change while runs keep passing.
