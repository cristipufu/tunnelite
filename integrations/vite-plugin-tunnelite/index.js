import { spawn } from "node:child_process";
import { createRequire } from "node:module";

function resolveCommand(binOption) {
  if (binOption) return { command: binOption, prefixArgs: [] };
  try {
    const require = createRequire(import.meta.url);
    return { command: process.execPath, prefixArgs: [require.resolve("@tunnelite/cli/tunnelite.js")] };
  } catch {
    return { command: "tunnelite", prefixArgs: [] };
  }
}

function allowedHostFor(publicUrl) {
  try {
    const { hostname } = new URL(publicUrl || "https://tunnelite.com");
    if (!hostname || hostname === "localhost" || /^[\d.:[\]]+$/.test(hostname)) return null;
    return hostname.startsWith(".") ? hostname : `.${hostname}`;
  } catch {
    return null;
  }
}

export function localTargetUrl(address, httpsEnabled) {
  const scheme = httpsEnabled ? "https" : "http";
  const host = address.address === "127.0.0.1"
    ? "127.0.0.1"
    : address.address === "::1"
      ? "[::1]"
      : "localhost";
  return `${scheme}://${host}:${address.port}`;
}

// Spawns the Tunnelite CLI (via @tunnelite/cli if installed, options.bin, or PATH).
export function tunnelite(options = {}) {
  let child = null;
  const stop = () => {
    if (child && child.exitCode === null && !child.killed) child.kill();
    child = null;
  };

  return {
    name: "tunnelite",
    apply: "serve",
    config(userConfig) {
      if (options.allowHosts === false || userConfig?.server?.allowedHosts === true) return;
      const host = allowedHostFor(options.publicUrl);
      if (!host) return;
      return { server: { allowedHosts: [host] } };
    },
    configureServer(server) {
      const start = () => {
        const address = server.httpServer?.address();
        if (!address || typeof address === "string") return;
        const httpsEnabled = Boolean(server.config?.server?.https);
        const args = [localTargetUrl(address, httpsEnabled), "--json"];
        if (httpsEnabled) args.push("--insecure-local");
        if (options.name) args.push("--name", String(options.name));
        if (options.publicUrl) args.push("--publicUrl", String(options.publicUrl));
        const { command, prefixArgs } = resolveCommand(options.bin);
        child = spawn(command, [...prefixArgs, ...args], { stdio: ["ignore", "pipe", "pipe"] });
        child.on("error", (err) => {
          const hint = err.code === "ENOENT"
            ? "tunnelite CLI was not found. Install @tunnelite/cli or add tunnelite to PATH."
            : err.message;
          server.config.logger.error(`tunnelite: ${hint}`);
          child = null;
        });
        let buffer = "";
        child.stdout.on("data", (chunk) => {
          buffer += chunk.toString();
          let newline = buffer.indexOf("\n");
          while (newline >= 0) {
            const line = buffer.slice(0, newline).trim();
            buffer = buffer.slice(newline + 1);
            newline = buffer.indexOf("\n");
            if (!line) continue;
            try {
              const event = JSON.parse(line);
              if (event.url) server.config.logger.info(`Tunnelite ${event.url}`);
            } catch {
              // A partial line is completed on the next chunk.
            }
          }
        });
        child.stderr.on("data", (chunk) => {
          const text = chunk.toString().trim();
          if (text) server.config.logger.info(text);
        });
        child.on("exit", (code) => {
          if (code) server.config.logger.warn(`tunnelite exited (${code})`);
        });
      };
      server.httpServer?.once("listening", start);
      server.httpServer?.once("close", stop);
      process.once("exit", stop);
    },
  };
}

export default tunnelite;
