# Frozen Forward-Migration Fixtures

Each version committed here (`v0.9.sql`, `v0.10.sql`, ...) is **frozen**.
Never edit a historical version fixture retroactively; add a new fixture file when a new schema release ships.

Companion files for each version live in a folder with the same base name (for example `v0.9/`):
- `setup-state.json`
- `settings.json`
- `network-devices.json`
- `thumbnails/manifest.json` (thumbnail cache directory layout & manifest schema)

`MigrationFixturesTests` loops over every `tests/fixtures/migrations/*.sql`, applies the current schema first,
seeds the frozen SQL fixture, runs `DatabaseBootstrap` / `LibraryMigrations.Apply()` forward to HEAD, validates
JSON fixtures and thumbnail layout, checks `PRAGMA integrity_check` and `PRAGMA foreign_key_check`, verifies
user data survival, and asserts idempotency on a second open.
