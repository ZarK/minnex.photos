# Vendored Minnex libraries

Packed with `pnpm pack` from `ZarK/minnex.core` at commit `e1542981d521f64f79d110cf7873b1e36208b425`, from built `dist/` outputs in each package. Replace them with published registry packages once `minnex.core` publishes them.

| File | Package | License | SHA-256 |
|---|---|---|---|
| `tjalve-minnex-storage-1.0.0.tgz` | `@tjalve/minnex-storage` 1.0.0: storage paths, app lock, storage contract, and crash-safe `MigrationSnapshot` | MIT | `26136d6a823950e8c4a8213dc08ddc0c7f99de12d3c9a8d9958f8ba92c37209d` |
| `tjalve-minnex-surfaces-0.1.0.tgz` | `@tjalve/minnex-surfaces` 0.1.0: surfaces contract, capabilities, and app records | MIT | `b7823e4a7ebce4fcbc720e823388238fdbe509b225ba9f7304da3995eabe3f86` |
| `tjalve-minnex-node-client-0.1.0.tgz` | `@tjalve/minnex-node-client` 0.1.0: Minnex.Node client and service launcher helpers | MIT | `86177fe32f586201fc9ed410a04dc66fd65563c58932ca63ac536a990cfd9769` |
| `tjalve-minnex-desktop-0.1.0.tgz` | `@tjalve/minnex-desktop` 0.1.0: hybrid-PQC signed update verification (`Ed25519 + ML-DSA-65`), unified `UpdateController`, build-baked `update-policy.json`, 5-category urgency resolver, `.prev` binary rollback, `minnex-pair-v2` PQC pairing, `minnex.security-policy/1`, unified `remote-connection/2`, and release governance | MIT | `32bec76becfa3ed20cb8b6237afd84c43d617cc454493a292b5c6f7f0c7986c3` |

`pnpm-workspace.yaml` points internal `@tjalve/minnex-*` dependencies at these vendored tarballs.

## Local stdlib shims

- `lodash-isequal-shim/` (MIT): replaces the deprecated `lodash.isequal@4.5.0` transitive dependency of `electron-updater` with Node's built-in `require("node:util").isDeepStrictEqual`, following the package's official deprecation notice without introducing extra third-party dependencies.
