#!/usr/bin/env node
import { spawn, spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync } from "node:fs";
import { access, chmod, copyFile, mkdir, mkdtemp, readFile, rename, rm, writeFile } from "node:fs/promises";
import { homedir, tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { archiveName, binaryName, checksumFor, releaseBase, runtimeId, versionPattern } from "./lib/release.js";

const packageRoot = path.dirname(fileURLToPath(import.meta.url));
const { version } = JSON.parse(await readFile(path.join(packageRoot, "package.json"), "utf8"));
const archiveCap = 150 * 1024 * 1024;

function fail(message) {
  console.error(`tunnelite: ${message}`);
  process.exit(1);
}

function launch(binary) {
  const child = spawn(binary, process.argv.slice(2), { stdio: "inherit" });
  // The terminal delivers Ctrl+C to the CLI. Stay up until that process exits.
  process.on("SIGINT", () => {});
  process.on("SIGTERM", () => child.kill("SIGTERM"));
  child.on("error", (error) => fail(error.message));
  child.on("exit", (code, signal) => process.exit(signal ? 1 : code ?? 1));
}

async function download(url) {
  const response = await fetch(url, { redirect: "follow" });
  if (!response.ok) fail(`download failed (${response.status}) for ${url}`);
  const reader = response.body?.getReader();
  if (!reader) fail(`empty response from ${url}`);
  const chunks = [];
  let size = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    size += value.byteLength;
    if (size > archiveCap) fail("release archive is larger than 150 MB");
    chunks.push(Buffer.from(value));
  }
  return Buffer.concat(chunks);
}

async function installBinary(rid) {
  const file = binaryName(rid);
  const root = process.env.TUNNELITE_CACHE || path.join(homedir(), ".cache", "tunnelite");
  const dest = path.join(root, version, rid, file);
  try {
    await access(dest);
    return dest;
  } catch {
    // The cache is filled below.
  }

  const archive = archiveName(rid);
  const base = releaseBase(version);
  console.error(`tunnelite: downloading ${archive}`);
  const sums = (await download(`${base}/SHA256SUMS`)).toString("utf8");
  const expected = checksumFor(sums, archive);
  if (!expected) fail(`SHA256SUMS has no entry for ${archive}`);
  const bytes = await download(`${base}/${archive}`);
  const actual = createHash("sha256").update(bytes).digest("hex");
  if (actual !== expected) fail(`checksum mismatch for ${archive}`);

  const temp = await mkdtemp(path.join(tmpdir(), "tunnelite-"));
  try {
    const archivePath = path.join(temp, archive);
    await writeFile(archivePath, bytes);
    const flags = archive.endsWith(".zip") ? ["-xf", archivePath, "-C", temp] : ["-xzf", archivePath, "-C", temp];
    const systemTar = process.platform === "win32"
      ? path.join(process.env.SystemRoot || "C:\\Windows", "System32", "tar.exe")
      : null;
    const tarBin = systemTar && existsSync(systemTar) ? systemTar : "tar";
    const extracted = spawnSync(tarBin, flags, { stdio: ["ignore", "ignore", "inherit"] });
    if (extracted.error) fail(extracted.error.message);
    if (extracted.status !== 0) fail(`could not unpack ${archive}`);
    await mkdir(path.dirname(dest), { recursive: true });
    const partial = `${dest}.partial`;
    await copyFile(path.join(temp, `tunnelite-${rid}`, file), partial);
    if (process.platform !== "win32") await chmod(partial, 0o755);
    await rename(partial, dest);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
  return dest;
}

if (!versionPattern.test(version)) fail(`package version ${version} is not a release`);
if (process.env.TUNNELITE_BIN) {
  launch(process.env.TUNNELITE_BIN);
} else {
  const rid = runtimeId();
  if (!rid) {
    fail(`${process.platform} ${process.arch} has no Tunnelite binary. Use linux, macOS, or Windows x64.`);
  }
  launch(await installBinary(rid));
}
