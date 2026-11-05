# pp-identity-edge

Identity and edge: auth (users, tokens, stream tickets), the API gateway, and the SSE stream gateway. One of the five repos of the paper-trading platform ([ADR-015](../docs/agent/decisions/ADR-015-domain-repos-with-umbrella.md)).

**This repo is normally cloned inside the umbrella repo `pp-platform` as `identity-edge/`** (`make clone` there). Open the umbrella folder, not this one. All the rules live there: read `../AGENTS.md` and `../docs/CONSTITUTION.md` first. If you opened this repo on its own, stop and open the umbrella.

## Components
| Folder | Scope, strategy, WPs, gate |
|---|---|
| `auth/` | [auth/AGENTS.md](auth/AGENTS.md) |
| `gateway/` | [gateway/AGENTS.md](gateway/AGENTS.md) |
| `stream-gateway/` | [stream-gateway/AGENTS.md](stream-gateway/AGENTS.md) |

## Rules in short (the full set is in ../AGENTS.md)
- One WP, one component folder. Its branch, commits and squash merge happen in **this** repo; its spec and Result live in the umbrella (`../docs/wp/<ID>.md`).
- Components share no code, not even inside this repo ([ADR-003](../docs/agent/decisions/ADR-003-no-shared-code.md)). They read the contracts from `../contracts/` at the release pinned in `contracts.version`, and never edit a copy.
- Money is never a float. Every consumer tolerates redelivery.
- Never commit component code on `main`: the pre-commit hook refuses it (`make hooks` in the umbrella).

## Gate
`make test` and `make lint` run every component's own targets.
