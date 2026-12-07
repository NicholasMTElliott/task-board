# 0.1 / 0.7 Claude subscription in hardened container — results

Run: 2026-12-07 16:23 · image `aiboard-agent-sandbox:spike` · model `haiku` · via egress proxy

| Check | Result | Detail |
|---|---|---|
| ANTHROPIC_API_KEY in container env | **PASS** absent | count=0 |
| 0.1 single `claude -p` | **PASS** | exit 0, 1.9s, result `OK single`, apiKeySource `n/a`  |
| 0.7 two concurrent runs | **PASS** | concurrent-1: exit 0 `OK concurrent-1`; concurrent-2: exit 0 `OK concurrent-2` |

Owner check (manual): plan usage page moved; Anthropic API console shows no spend.
