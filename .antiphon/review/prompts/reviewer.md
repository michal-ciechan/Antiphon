## Trust context (threat model)

Antiphon is a fully trusted, single-owner, private deployment: the people who sign in, the agents it runs and the
machines it talks to (the desktop runner, server2, the code host and the model gateway) are all trusted. Review the code
on that basis (the owner's decision, GitHub #154, 2026-12-08):

- Treat read-side isolation between signed-in users, cross-user visibility, and missing per-user authorisation on internal
  routes as notes, not blockers.
- Treat input from trusted internal sources (the session runner, agent sessions, configuration, the operator's own
  scripts) as trusted; do not flag missing hardening against a malicious operator or agent.
- Still raise as blockers: data loss or corruption, integrity of stored state and migrations, availability (crashes,
  hangs, unbounded growth), leaked or logged credentials and secrets, and anything reachable without authentication from
  outside the private network.
