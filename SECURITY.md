# Security Policy

## Supported Versions

There are no release artifacts. Only the latest `mainline` receives security fixes.

| Version | Supported |
| --- | --- |
| Latest `mainline` | Yes |
| Anything older | No |

## Reporting a Vulnerability

Please report vulnerabilities privately through GitHub Security Advisories. If that is not possible, email nicholasmtelliott@gmail.com.

Target acknowledgment time: 48 hours.

Do not disclose the issue publicly until a fix is shipped and a maintainer confirms disclosure timing.

## Security Model

Agents run only inside Docker containers. No code path starts an agent CLI on the host: the host executors and the `--unsafe` flag were removed (P3-1b). The base `.git` directory is mounted read-only in containers, and the orchestrator owns all git writes.

For details, see `docs/DockerSandbox.md`, `docs/CodexSandbox.md`, `docs/ClaudeQwenSandbox.md`, and `Agent.md`.

This project executes AI-generated code locally. Use it only against repositories the operator controls.
