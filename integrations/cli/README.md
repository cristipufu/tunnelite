# @tunnelite/cli

The npm package for the Tunnelite command. `npx` downloads the NativeAOT binary for this machine from the matching GitHub release and checks `SHA256SUMS` before it runs.

```sh
npx @tunnelite/cli http://localhost:3000
```

A global install puts `tunnelite` on `PATH`, which the Vite plugin expects:

```sh
npm install -g @tunnelite/cli
tunnelite http://localhost:3000
```

The package supports the same machines as the GitHub release: Linux x64 and arm64, macOS x64 and arm64, and Windows x64. The binary is cached under `~/.cache/tunnelite` (or `TUNNELITE_CACHE`). `TUNNELITE_BIN` points at a binary you already have.

Release tags publish this package and `@tunnelite/vite-plugin` with GitHub OIDC. There is no npm token in the workflow. npm can attach a trusted publisher only after a package exists, so the first version is a placeholder published from your machine. On npm, allow `npm publish` for the publisher. A configuration that only allows staged publishing will not complete the release. The publisher expires if a tag does not publish within 48 hours.
