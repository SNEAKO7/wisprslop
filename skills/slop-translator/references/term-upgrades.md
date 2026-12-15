# Term upgrades

Lay phrasing → the precise term an expert would use, and what the term lets you ask for.
Use a term only when it clearly names the user's idea.

| They say | Term | What it buys |
|---|---|---|
| make it remember stuff between runs | persist state / persistence | choose storage, define what survives restart |
| it's slow when lots of people use it | latency under concurrent load | load test, p95 latency target |
| it breaks sometimes, randomly | intermittent / flaky failure, race condition | reproduce with a loop, add a failing test |
| check it actually works | acceptance criteria, end-to-end test | a runnable pass/fail check |
| clean up the code | refactor (behaviour-preserving) | tests before and after must match |
| make it not crash on bad input | input validation, error handling | list invalid inputs, expected errors |
| the thing that decides who can do what | authorization (authz), RBAC | roles, permissions matrix |
| log in stuff | authentication (authn), SSO, OAuth | identity provider, token flow |
| keep the old one working while we switch | backward compatibility, migration path | deprecation window, dual-write |
| do it in the background | asynchronous job, queue, worker | retries, idempotency, job status |
| don't do it twice if it runs again | idempotent operation | safe retries |
| see what's happening in prod | observability: logs, metrics, traces | dashboards, alerts on thresholds |
| roll it back if it goes wrong | rollback plan, feature flag | kill switch, canary release |
| make it look like X | visual parity, design reference | screenshot comparison against X |
| the boxes and how they talk | architecture diagram, data flow | components, interfaces, contracts |
| one source of truth for the settings | configuration management | schema, defaults, overrides |
| it should feel instant | perceived latency, optimistic UI | target in ms, skeleton states |
| copy how app X does it | reverse engineering, behavioural spec | observed behaviour list to match |
| make the prompt better | specify goal, constraints, success criteria | a prompt an agent can verify against |
| split the big task up | decomposition into verifiable units | each unit landable and testable alone |
| make sure it doesn't break other stuff | blast radius, regression testing | list dependents, run their tests |
| speed it up | profile, then optimize the hot path | measure before and after |
| make it work offline / on my machine | local-first, no network dependency | define what needs network, fallback |
| run it when the computer starts | autostart / startup task | Run key, scheduled task, service |
| put it in the corner, always on top | always-on-top overlay, non-activating window | focus rules, click-through |

When a request could mean two problems, name both with the sign that separates them:
"it's slow" → slow per request (profile the code path) vs slow under load (load test).
