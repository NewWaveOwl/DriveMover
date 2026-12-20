# Contributing

1. Pick a ready issue from the [project board](https://github.com/users/NewWaveOwl/projects/6) and clarify scope or dependencies on the issue when useful.
2. Branch from main using `feat/<issue>-short-name`, `fix/<issue>-short-name`, or `docs/<issue>-short-name`.
3. Keep changes focused. Follow the architecture and safety rules in [AGENTS.md](AGENTS.md).
4. Use synthetic files and temporary test locations. Never test against somebody's personal migration or commit credentials.
5. Run the solution build and tests. Include observed UI behavior or screenshots for interface changes and describe any unverified behavior.
6. Open a PR linking the issue. CI must pass before merging. Update the board as work progresses.

## Board workflow

Backlog → Ready → In Progress → In Review → Done. Blocked is used when an identified dependency prevents progress. P0 is essential for a safe MVP, P1 is important, and P2 is planned expansion.

Be respectful and precise in discussions. Report security issues privately according to [SECURITY.md](SECURITY.md).
