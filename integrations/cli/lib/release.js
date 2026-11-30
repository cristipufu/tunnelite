// Maps a Node process onto the NativeAOT archive names published by release.yml.
const runtimeIds = {
  "linux-x64": "linux-x64",
  "linux-arm64": "linux-arm64",
  "darwin-x64": "osx-x64",
  "darwin-arm64": "osx-arm64",
  "win32-x64": "win-x64",
};

export const versionPattern = /^[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z]+)*$/;

export function runtimeId(platform = process.platform, arch = process.arch) {
  return runtimeIds[`${platform}-${arch}`] ?? null;
}

export function archiveName(rid) {
  return rid.startsWith("win-") ? `tunnelite-${rid}.zip` : `tunnelite-${rid}.tar.gz`;
}

export function binaryName(rid) {
  return rid.startsWith("win-") ? "tunnelite.exe" : "tunnelite";
}

export function releaseBase(version, repo = "cristipufu/tunnelite") {
  if (!versionPattern.test(version)) {
    throw new Error(`unsupported tunnelite version ${version}`);
  }
  return `https://github.com/${repo}/releases/download/v${version}`;
}

// sha256sum writes "hash  name" or "hash *name".
export function checksumFor(sums, fileName) {
  for (const line of sums.split(/\r?\n/)) {
    const match = /^([a-fA-F0-9]{64})\s+\*?(\S+)$/.exec(line.trim());
    if (match && match[2] === fileName) return match[1].toLowerCase();
  }
  return null;
}
