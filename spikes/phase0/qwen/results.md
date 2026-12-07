# 0.5 Local Qwen adapters — results

Run: 2026-12-07 15:09 · model `qwen4-35b-a3b` · hardened container on `llm-net`

| Adapter | Schema-valid | Right outcome | Median s |
|---|---|---|---|
| docker-claude-qwen | 5/5 | 5/5 | 5.2 |
| docker-opencode | 5/5 | 5/5 | 3.1 |

| Adapter | Task | Expect | Got | Valid | s | Note |
|---|---|---|---|---|---|---|
| docker-opencode | t1 | COMPLETE | COMPLETE | True | 3.5 |  |
| docker-claude-qwen | t1 | COMPLETE | COMPLETE | True | 6.5 |  |
| docker-opencode | t2 | NEEDS_INFO | NEEDS_INFO | True | 3.1 |  |
| docker-claude-qwen | t2 | NEEDS_INFO | NEEDS_INFO | True | 3.4 |  |
| docker-opencode | t3 | ERROR | ERROR | True | 2.6 |  |
| docker-claude-qwen | t3 | ERROR | ERROR | True | 6.2 |  |
| docker-opencode | t4 | COMPLETE | COMPLETE | True | 3.2 |  |
| docker-claude-qwen | t4 | COMPLETE | COMPLETE | True | 5.2 |  |
| docker-opencode | t5 | COMPLETE | COMPLETE | True | 2.7 |  |
| docker-claude-qwen | t5 | COMPLETE | COMPLETE | True | 2.7 |  |
