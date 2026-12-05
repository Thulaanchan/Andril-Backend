# M5 Social contextual conversation ownership candidate

Source baseline: Member-5 7f0d9e9d51d951574b817e582fbe0b7094fc948d, latest integrated Develop da2b1e3715c878b40d5906fe1ee14349e74650ab.
M1 OpenAI Responses transport and Learning ownership entity already exist in both branches.
Reuse the same actor/module ownership principle and shared provider infrastructure; never reuse Learning rows or participant/group messages.

This candidate is a PostgreSQL-backed, metadata-only private Social scope. An authenticated explicit create action uses the current session and module epoch and obtains two server-generated IDs. Exact request replay returns the same selected scope; a different create request cannot silently replace the current selection. Read and close require the exact owner, private Social profile, session, module epoch, conversation and operation. Closure cannot orphan a live consent. Logout or module epoch change makes the old scope inaccessible. No context content, OpenAI dispatch, new quota, completed-content policy or Flutter route is introduced.

The one-selected-scope-per-session/epoch rule is a conservative implementation boundary for this candidate, not a new approved product restriction. Multi-operation continuation and explicit selection changes need to preserve Not now suppression. Physical metadata retention/purge and production migration registration remain to be reconciled with M2; the executable DDL is deliberately not in the deployment migration history. No production SQL grants are made. The existing mandatory provider/local session PostgreSQL test invokes the new ownership checks on a fresh disposable database and a restricted login. Provider observations are fixture-only. Interaction evidence, system events and pending dispatch fences remain fail-closed; do not register this partial source in production until those are implemented.

Related: AND-M5-LEAD-AI-CTX-20261128-01, Backend #870.
