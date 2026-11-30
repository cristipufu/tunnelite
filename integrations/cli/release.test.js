import assert from "node:assert/strict";
import test from "node:test";
import { archiveName, binaryName, checksumFor, releaseBase, runtimeId } from "./lib/release.js";

test("runtime ids match the release archives", () => {
  assert.equal(runtimeId("linux", "x64"), "linux-x64");
  assert.equal(runtimeId("linux", "arm64"), "linux-arm64");
  assert.equal(runtimeId("darwin", "x64"), "osx-x64");
  assert.equal(runtimeId("darwin", "arm64"), "osx-arm64");
  assert.equal(runtimeId("win32", "x64"), "win-x64");
  assert.equal(runtimeId("linux", "ppc64"), null);
});

test("archive names follow the release assets", () => {
  assert.equal(archiveName("linux-x64"), "tunnelite-linux-x64.tar.gz");
  assert.equal(archiveName("win-x64"), "tunnelite-win-x64.zip");
  assert.equal(binaryName("osx-arm64"), "tunnelite");
  assert.equal(binaryName("win-x64"), "tunnelite.exe");
});

test("release URLs use the v tag", () => {
  assert.equal(
    releaseBase("1.2.3"),
    "https://github.com/cristipufu/tunnelite/releases/download/v1.2.3",
  );
  assert.throws(() => releaseBase("1.2.3/../secret"), /unsupported tunnelite version/);
});

test("checksum lines accept both sha256sum spellings", () => {
  const sums = [
    "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  tunnelite-linux-x64.tar.gz",
    "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb *tunnelite-win-x64.zip",
    "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc  other.txt",
  ].join("\n");
  assert.equal(checksumFor(sums, "tunnelite-linux-x64.tar.gz"), "a".repeat(64));
  assert.equal(checksumFor(sums, "tunnelite-win-x64.zip"), "b".repeat(64));
  assert.equal(checksumFor(sums, "missing.tar.gz"), null);
});
