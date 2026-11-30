import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import test from "node:test";
import { localTargetUrl, tunnelite } from "./index.js";

test("config adds wildcard relay domain to server.allowedHosts", () => {
  const plugin = tunnelite();
  assert.deepEqual(plugin.config({}), { server: { allowedHosts: [".tunnelite.com"] } });

  const custom = tunnelite({ publicUrl: "https://tunnel.example.com" });
  assert.deepEqual(custom.config({}), { server: { allowedHosts: [".tunnel.example.com"] } });

  const disabled = tunnelite({ allowHosts: false });
  assert.equal(disabled.config({}), undefined);
});

test("localTargetUrl handles IPv6, IPv4, wildcard binds, and HTTPS", () => {
  assert.equal(localTargetUrl({ address: "::1", port: 5173 }, false), "http://[::1]:5173");
  assert.equal(localTargetUrl({ address: "127.0.0.1", port: 5173 }, false), "http://127.0.0.1:5173");
  assert.equal(localTargetUrl({ address: "::", port: 5173 }, true), "https://localhost:5173");
});

test("missing binary logs an error instead of crashing the Vite process", async () => {
  const errors = [];
  const httpServer = new EventEmitter();
  httpServer.address = () => ({ address: "::1", port: 5173 });

  const plugin = tunnelite({ bin: "/nonexistent/tunnelite-missing-bin" });
  plugin.configureServer({
    httpServer,
    config: {
      server: { https: false },
      logger: {
        info() {},
        warn() {},
        error(msg) { errors.push(msg); },
      },
    },
  });

  httpServer.emit("listening");
  await new Promise((resolve) => setTimeout(resolve, 50));
  assert.equal(errors.length, 1);
  assert.match(errors[0], /not found/);
});
