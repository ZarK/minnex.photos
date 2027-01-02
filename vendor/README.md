# Vendored Minnex libraries

Packed with `pnpm pack` from `ZarK/minnex.core` at commit `92452cc87c8b1f2b2eb474db57c63a9e1bed96ad`, from built `dist/` outputs in each package. Replace them with published registry packages once `minnex.core` publishes them.

| File | Package | License | SHA-256 |
|---|---|---|---|
| `tjalve-minnex-storage-1.0.0.tgz` | `@tjalve/minnex-storage` 1.0.0: storage paths, app lock, storage contract, and crash-safe `MigrationSnapshot` | MIT | `26136d6a823950e8c4a8213dc08ddc0c7f99de12d3c9a8d9958f8ba92c37209d` |
| `tjalve-minnex-surfaces-0.1.0.tgz` | `@tjalve/minnex-surfaces` 0.1.0: surfaces contract, capabilities, and app records | MIT | `b7823e4a7ebce4fcbc720e823388238fdbe509b225ba9f7304da3995eabe3f86` |
| `tjalve-minnex-node-client-0.1.0.tgz` | `@tjalve/minnex-node-client` 0.1.0: Minnex.Node client and service launcher helpers | MIT | `86177fe32f586201fc9ed410a04dc66fd65563c58932ca63ac536a990cfd9769` |
| `tjalve-minnex-desktop-0.1.0.tgz` | `@tjalve/minnex-desktop` 0.1.0: hybrid-PQC signed update verification (`Ed25519 + ML-DSA-65`), unified `UpdateController`, build-baked `update-policy.json`, 5-category urgency resolver, `.prev` binary rollback, `minnex-pair-v2` PQC pairing, `minnex.security-policy/1`, unified `remote-connection/2`, and release governance | MIT | `e56b450c23d329e00a03c0a1de21b93960fff78d0547a7cd00ab813657815e6e` |

`pnpm-workspace.yaml` points internal `@tjalve/minnex-*` dependencies at these vendored tarballs.

## Local stdlib shims

- `lodash-isequal-shim/` (MIT): replaces the deprecated `lodash.isequal@4.5.0` transitive dependency of `electron-updater` with Node's built-in `require("node:util").isDeepStrictEqual`, following the package's official deprecation notice without introducing extra third-party dependencies.
