import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { createRequire } from "node:module";

const WEB_DIR = path.resolve(import.meta.dirname, "..");
const require = createRequire(import.meta.url);
const viteRequire = createRequire(require.resolve("vite/package.json"));
const esbuild = viteRequire("esbuild");

const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "ou-web-tests-"));
const outFile = path.join(tmpDir, "safetyLogic.test.mjs");

try {
  await esbuild.build({
    entryPoints: [path.join(WEB_DIR, "tests", "safetyLogic.test.ts")],
    bundle: true,
    format: "esm",
    platform: "node",
    packages: "external",
    outfile: outFile,
  });

  execFileSync(process.execPath, ["--test", outFile], { stdio: "inherit" });
} finally {
  fs.rmSync(tmpDir, { recursive: true, force: true });
}
