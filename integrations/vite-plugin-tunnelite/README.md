# @tunnelite/vite-plugin

Starts the `tunnelite` CLI when the Vite dev server listens, configures Vite's `server.allowedHosts` for the relay domain, passes `--json`, and prints the public URL. An optional `name` keeps the same protected public address as `tunnelite --name`.

Install the plugin alongside `@tunnelite/cli` (or install `tunnelite` on `PATH` via the install script or Homebrew):

```sh
npm install -D @tunnelite/vite-plugin @tunnelite/cli
```

```js
import { defineConfig } from "vite";
import tunnelite from "@tunnelite/vite-plugin";

export default defineConfig({
  plugins: [tunnelite({ name: "app" })],
});
```

`bin` overrides the executable path. `publicUrl` points the CLI at a self-hosted relay. Set `allowHosts: false` to manage Vite's `server.allowedHosts` yourself. The plugin does not enable pairing or `tunnelite acp`.
