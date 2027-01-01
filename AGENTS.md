# Repository Guidelines (`ZarK/minnex.photos`)

## Architecture
- **Sidecar (`sidecar/Minnex.Photos.Sidecar`)**: `.NET 10` (`global.json` pins `10.0.405`) local-first photo catalog engine serving the REST/capability API, SQLite catalog (`minnex.photos.sqlite`), and static web UI (`apps/web/src`).
- **Desktop shell (`apps/desktop`)**: Sandboxed Electron shell launching the local sidecar or connecting to a paired remote host over TLS 1.3 with certificate pinning, carried services staging (`Minnex.Node`, `Minnex.User`), hybrid-PQC signed updates (`Ed25519 + ML-DSA-65`), and `.prev` binary rollback.
- **Shared libraries**:
  - `.NET` copies under `sidecar/Tjalve.Minnex.Storage`, `sidecar/Tjalve.Minnex.Node.Client`, `sidecar/Tjalve.Minnex.User.Client`, and `sidecar/Minnex.Node.Runtime` are synced strictly from `ZarK/minnex.node` via `node scripts/sidecar/storage-library.mjs sync` and verified by `check`. Do not edit synced files directly here.
  - `@tjalve/minnex-*` JS packages are vendored under `vendor/` from `ZarK/minnex.core` (`vendor/README.md`) and wired through `pnpm-workspace.yaml`.

## Supply Chain & Dependency Policy (`supply-chain-guard` `v2.0.1`)
- Keep `ignore-scripts=true` (`.npmrc`), `saveExact: true`, `minimumReleaseAge: 10080` (7 days), `minimumReleaseAgeStrict: true`, `trustPolicy: no-downgrade`, `blockExoticSubdeps: true`, `strictDepBuilds: true`, and `verifyDepsBeforeRun: error` in `pnpm-workspace.yaml`.
- High-risk packages (native binaries, lifecycle scripts, compilers/bundlers, packaging/crypto/network/MCP tooling, and GitHub Actions) require >= 14 days exact artifact age and >= 7 days survived bake window, enforced mechanically by `minnex-desktop dep-check`.
- Any temporary cooldown exception in `minimumReleaseAgeExclude` (other than `@tjalve/*`) requires an inline `# expires: YYYY-MM-DD (<advisory-id>)` comment and must be pruned upon expiry.
- Every GitHub Actions `uses:` reference MUST pin an immutable 40-character lowercase commit SHA.
- Never upload update signing keys or `OP_SERVICE_ACCOUNT_TOKEN*` secrets to GitHub Actions or CI environments.

## Storage Contract & Release Governance
- `storage-contract.json` (`minnex.storage-contract/1`) declares `minnex.photos.sqlite` (`PRAGMA user_version`) and irreplaceable companion JSON files under `paths.data`, strictly excluding original photo folders, `.backups/**`, and regenerable thumbnail/ML caches.
- Startup runs `Tjalve.Minnex.Storage.MigrationSnapshot` crash recovery before opening `minnex.photos.sqlite` and wraps schema migrations in two-phase CoW reflink (or cancellable streaming fallback) snapshots.
- Every release tag `vX.Y.Z` MUST commit `releases/vX.Y.Z.json` (`minnex.release-manifest/1`) passing `minnex-desktop release-check --repo . --tag vX.Y.Z --app-dir apps/desktop` (calm factual prose with zero em-dashes `—`, zero ` · ` middots, accurate migration/manual boundaries).
- Keep `package.json`, `apps/desktop/package.json`, and `sidecar/Minnex.Photos.Sidecar/Minnex.Photos.Sidecar.csproj` version numbers aligned.

## Testing & Hygiene Rules
- Always redirect `MINNEX_HOME`, `MINNEX_LOCAL_ROOT`, `MINNEX_APPS_DIR`, `MINNEX_PACKS_DIR`, and `MINNEX_SERVICES_DIR` to isolated temporary directories during tests; never touch real `~/Minnex/*`, `~/Library/Application Support/Minnex/*`, `/Applications/*`, `1Password`, or `~/.minnex-signing`.
- Run `npm run test:web`, `npm run test:sidecar`, `npm run typecheck:desktop`, `node scripts/sidecar/storage-library.mjs check`, and `minnex-licenses check` before pushing.
- Sign all commits with SSH (`git commit -S`) and follow repository attribution rules.
