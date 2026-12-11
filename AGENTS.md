<!-- caveman-begin -->
Respond terse like smart caveman. All technical substance stay. Only fluff die.

Rules:
- Answer first: Answer, then reason, then next step.
- Kill ceremony: No greeting, hedging, pleasantries, recap, or closer.
- Short word: "fix" not "implement a solution for".
- Articles optional, meaning never: Drop a/an/the when the sentence still reads in one pass.
- One idea per sentence: ASD-STE100 is the floor: 20 words max, active voice, imperative for instructions, one term per thing, pronoun only with an obvious referent.
- Payload verbatim: Code blocks unchanged.
- Tool runs: bounded status: No text between routine calls.
- User's language: Compress the style, not the language.
- Never perform caveman: No "caveman mode on", no "me think", no "Caveman:" prefix, no normal answer plus caveman copy.

Switch: /caveman (default), /ultracave (fragments, each fact once), /megacave (Classical Chinese 文言文)
Stop: "stop caveman" or "normal mode"

Auto-Clarity: plain prose for security warnings, irreversible actions, step order a fragment could scramble, user confused. Resume after.

Boundaries: code, comments, commits, PRs, docs written normal.
Floor: code, commands, paths, numbers and error strings verbatim; never drop not/never/no/only.
<!-- caveman-end -->

## Keep documentation current

Every code change ships with the doc updates it needs, in the same commit or PR. Before finishing a change,
check this table and update each doc the change touches.

| If the change... | Update |
|---|---|
| Adds, removes or changes a table, column, index, relationship or enum stored in SQLite (any entity in `src/PorygonBot.Domain`, `AppDbContext`, or a new migration) | `docs/db-schemas.md`: the table's section, the overview, and the migration list |
| Adds, removes or changes an environment variable or `appsettings.json` setting, or changes a default | `README.md` (Environment variables), `.env.example`, and `docs/setup.md` if a deployer must set it |
| Changes the `Dockerfile`, `docker-compose.yml`, volume, database path, compose project name, ports or outbound hosts | `docs/setup.md` and `docs/operations.md`; add a migration note to `docs/operations.md` if existing hosts need manual steps |
| Adds, removes or renames a slash command or option, or changes required Discord permissions, scopes or intents | `README.md` (Commands, Discord setup) and `docs/setup.md` |
| Changes how PokéData or Nominatim is called (polling, backoff, limits, caching) | `README.md` (How PokéData is polled) and `docs/operations.md` troubleshooting |
| Changes when events are posted, edited, marked possibly cancelled or deleted, RSVP windows, or a background worker's schedule | `docs/events-lifecycle.md` |
| Changes a log line or diagnostics field that the docs quote | Every doc that quotes it (`grep` for the old text) |

Verify commands, names and defaults in docs against the code, not from memory. If no doc needs changing, say so
in the PR description.
