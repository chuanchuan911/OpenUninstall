import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { createRequire } from "node:module";

const WEB_DIR = path.resolve(import.meta.dirname, "..");
const require = createRequire(import.meta.url);
const viteRequire = createRequire(require.resolve("vite/package.json"));
const esbuild = viteRequire("esbuild");

// Keep external React and jsdom dependencies resolvable from the test bundles.
const tmpDir = fs.mkdtempSync(path.join(WEB_DIR, "node_modules", ".ou-web-tests-"));
const benchmark = process.argv[2] === "--bench";
const tests = benchmark ? ["large-list.bench.ts"] : ["safetyLogic.test.ts", "interactions.test.tsx"];

try {
  await esbuild.build({
    entryPoints: tests.map((file) => path.join(WEB_DIR, "tests", file)),
    bundle: true,
    format: "esm",
    platform: "node",
    packages: "external",
    outdir: tmpDir,
    outExtension: { ".js": ".mjs" },
    jsx: "automatic",
  });

  const outputs = tests.map((file) => path.join(tmpDir, file.replace(/\.tsx?$/, ".mjs")));
  const args = benchmark ? [...outputs, ...process.argv.slice(3)] : ["--test", ...outputs];
  execFileSync(process.execPath, args, { stdio: "inherit" });
} finally {
  fs.rmSync(tmpDir, { recursive: true, force: true });
}
