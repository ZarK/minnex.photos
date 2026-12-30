# Minnex Photos

Local-first photo and video library application by [ZarK](https://github.com/ZarK).

Minnex Photos organizes your photo and video folders without modifying or uploading your original files. It runs a local .NET engine paired with a web interface and an Electron desktop window. AI search, face and pet grouping, text recognition, and offline maps run locally on your hardware using SHA-256-verified packs from [Minnex Node](https://github.com/ZarK/minnex.node).

## Download & Install

Prebuilt installers for **macOS**, **Windows**, and **Linux** are available on [minnex.app/download](https://minnex.app/download/) (recommended, with step-by-step setup guidance) and on [GitHub Releases](https://github.com/ZarK/minnex.photos/releases/latest).

> [!NOTE]
> **Windows SmartScreen warning:** macOS installers are signed and notarized with Apple Developer ID, while the Windows beta `.exe` installer does not have a paid Windows code-signing certificate yet. Because of that, Windows Defender SmartScreen flags it as an *"Unknown publisher"* — click **More info → Run anyway** to install (see [minnex.app/download](https://minnex.app/download/) for step-by-step screenshots). Every release is built in GitHub Actions with `SHA256SUMS.txt` and verifiable build provenance (`gh attestation verify <installer> -R ZarK/minnex.photos`).

## Local Prerequisites

- Python 3.11 or newer for repository validation and test-data scripts.
- Node.js 22 or newer for desktop tooling and web tests.
- Electron CLI available on `PATH` or installed in the checkout for launching the desktop app.
- .NET SDK 10.0.101 or newer within the 10.0 feature band for the sidecar engine (`global.json` pins this contract with `latestFeature` roll-forward).
- Git and Bash for validation scripts.

The optional AI models, offline maps, and external media tools are not checked into this repository. See [docs/setup-resources.md](docs/setup-resources.md) for where each resource comes from and where the engine looks for it.

Run the prerequisite check before starting work on a new machine:

```bash
npm run doctor
```

## Run The App

From the repository root:

```bash
npm start
```

`npm start` restores the sidecar project assets, launches the desktop app, and starts the local sidecar for the desktop session. If Electron is installed in the checkout, the launcher uses it automatically; otherwise it uses an `electron` executable from `PATH`.

The library lives in one folder, `~/Minnex/Photos`, on Windows, macOS, and Linux (the storage contract of [minnex.core](https://github.com/ZarK/minnex.core)). It holds the data that cannot be regenerated: names, places, trips, albums, answers, readings, and settings in `minnex.photos.sqlite`. Your original photos stay untouched in your own folders. Back up `~/Minnex/Photos` to keep your library work.

Thumbnails, filter facets, text vectors, and map indexes live in the OS cache folder (`%LOCALAPPDATA%\Minnex\Photos\Cache`, `~/Library/Caches/Minnex/Photos`, or `~/.cache/minnex/photos`), and the engine regenerates them if cleared. For photos stored on a NAS, **Settings > Library** can keep previews inside the library folder instead. Set `MINNEX_PHOTOS_HOME` (or start the engine with `--data <folder>`) to use a different folder. The engine never stores a library in the system temp folder, and one engine runs per library folder.

On Windows, use PowerShell or Git Bash from a Git for Windows install. Workflow scripts use Python for JSON handling so the same commands work on Windows, macOS, and Linux.

## Runtime And Validation Commands

| Command | Purpose |
|---------|---------|
| `npm run doctor` | Check cross-platform prerequisites and print setup guidance. |
| `npm run deps:install` | Restore sidecar dependencies for offline builds and tests. |
| `npm start` / `npm run start:desktop` | Restore sidecar assets, launch the desktop app, and start the local sidecar. |
| `npm run desktop:typecheck` | Syntax check desktop shell sources and release scripts. |
| `npm run build` / `npm run sidecar:build` | Build the sidecar solution in `sidecar/Minnex.Photos.sln`. |
| `npm run sidecar:restore` | Restore sidecar solution dependencies explicitly. |
| `npm run sidecar:test` | Run sidecar tests from restored assets. |
| `npm run sidecar:launch` | Launch the sidecar on the library folder (`~/Minnex/Photos` or `MINNEX_PHOTOS_HOME`). |
| `npm run test:web` | Run web UI and client logic unit tests. |
| `npm run desktop:launch` | Launch the Electron desktop app against the local sidecar. |
| `npm run licenses:check` | Verify third-party and bundled tool licenses against `minnex-licenses.json`. |
| `./scripts/validate-test-media-corpus.sh` | Validate the test media corpus manifests and fixtures. |

On a clean checkout, run `npm run deps:install` before `sidecar:build`, `sidecar:test`, or `sidecar:launch`.

## Repository Layout

- `apps/web/src/`: web interface served by the sidecar to the desktop window and browsers.
- `apps/desktop/`: Electron desktop window and packaging configuration.
- `sidecar/Minnex.Photos.Sidecar/`: local .NET sidecar engine and HTTP/MCP API.
- `sidecar/Minnex.Photos.Sidecar.Tests/`: sidecar test suite.
- `tests/`: web unit tests, migration fixtures, and E2E harness tests.
- `docs/setup-resources.md`: guide for local AI model packs, offline maps, and external tools.

## Privacy

Minnex Photos works offline by default and keeps your media and catalog on your own computer. See [PRIVACY.md](PRIVACY.md) for details on local-first storage and opt-in network features.

## Security

Report vulnerabilities privately through GitHub rather than public issues. See [SECURITY.md](SECURITY.md).

## License

GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later). See [LICENSE](LICENSE). The vendored client and storage libraries under `sidecar/Tjalve.Minnex.*` are MIT licensed (see each folder's `LICENSE`). Optional AI model packs are downloaded separately and keep the license declared in each pack manifest.

For commercial licensing inquiries (for organizations that cannot use AGPL-3.0 or commercial use of Minnex-trained models), contact [licensing@minnex.app](mailto:licensing@minnex.app).
