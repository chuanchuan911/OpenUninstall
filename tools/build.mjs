import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";

const ROOT = path.resolve(import.meta.dirname, "..");
const SIGN_THUMBPRINT = (process.env.OU_SIGN_THUMBPRINT || "").trim();

function run(cmd, args, cwd = ROOT) {
  console.log(`\n> ${cmd} ${args.join(" ")}`);
  if (process.platform === "win32" && cmd === "pnpm") {
    execFileSync("cmd.exe", ["/d", "/s", "/c", "pnpm", ...args], { cwd, stdio: "inherit" });
  } else {
    execFileSync(cmd, args, { cwd, stdio: "inherit" });
  }
}

function findSignTool() {
  const base = "C:\\Program Files (x86)\\Windows Kits\\10\\bin";
  if (!fs.existsSync(base)) return null;
  const vers = fs
    .readdirSync(base)
    .filter((d) => d.startsWith("10."))
    .sort()
    .reverse();
  for (const v of vers) {
    const p = path.join(base, v, "x64", "signtool.exe");
    if (fs.existsSync(p)) return p;
  }
  return null;
}

// 1. Build vendored BCU helper executables
for (const helper of [
  "third_party/bcu/source/StoreAppHelper/StoreAppHelper.csproj",
  "third_party/bcu/source/SteamHelper/SteamHelper.csproj",
  "third_party/bcu/source/OculusHelper/OculusHelper.csproj",
]) {
  run("dotnet", ["build", helper, "-c", "Release", "-p:Platform=x64", "--nologo", "-v", "minimal"]);
}

// 2. Build modern React + Tailwind frontend
run("pnpm", ["install", "--frozen-lockfile"], path.join(ROOT, "web"));
run("pnpm", ["build"], path.join(ROOT, "web"));

// 3. Build Host & CLI
run("dotnet", ["build", "src/OpenUninstall.Host/OpenUninstall.Host.csproj", "-c", "Release", "-p:Platform=x64", "--nologo", "-v", "minimal"]);
run("dotnet", ["build", "src/OpenUninstall.Cli/OpenUninstall.Cli.csproj", "-c", "Release", "-p:Platform=x64", "--nologo", "-v", "minimal"]);

// 4. Assemble clean portable distribution in dist/OpenUninstall
const distDir = path.join(ROOT, "dist", "OpenUninstall");
fs.rmSync(distDir, { recursive: true, force: true });
fs.mkdirSync(distDir, { recursive: true });

const hostOut = path.join(ROOT, "src", "OpenUninstall.Host", "bin", "x64", "Release", "net8.0-windows10.0.18362.0");
const cliOut = path.join(ROOT, "src", "OpenUninstall.Cli", "bin", "x64", "Release", "net8.0-windows10.0.18362.0");

fs.cpSync(hostOut, distDir, { recursive: true });
for (const cliFile of ["oucli.exe", "oucli.dll", "oucli.deps.json", "oucli.runtimeconfig.json"]) {
  const src = path.join(cliOut, cliFile);
  if (fs.existsSync(src)) fs.copyFileSync(src, path.join(distDir, cliFile));
}
for (const doc of ["LICENSE", "NOTICE", "THIRD_PARTY.md", "README.md"]) {
  fs.copyFileSync(path.join(ROOT, doc), path.join(distDir, doc));
}
fs.copyFileSync(path.join(ROOT, "third_party", "bcu", "Licence.txt"), path.join(distDir, "BCU-LICENSE.txt"));

// 5. Optional local Authenticode signing when OU_SIGN_THUMBPRINT is provided
const signtool = findSignTool();
if (SIGN_THUMBPRINT && signtool && !process.env.OU_NO_SIGN) {
  for (const bin of ["OpenUninstall.exe", "oucli.exe"]) {
    const target = path.join(distDir, bin);
    const res = spawnSync(signtool, ["sign", "/sha1", SIGN_THUMBPRINT, "/fd", "SHA256", target], {
      encoding: "utf8",
    });
    if (res.status === 0) {
      console.log(`[SIGN] Signed ${bin} with cert ${SIGN_THUMBPRINT}`);
    } else {
      console.log(`[SIGN] Skipped signing ${bin} (cert unavailable or signtool returned ${res.status})`);
    }
  }
} else {
  console.log("[SIGN] Skipped Authenticode signing (set OU_SIGN_THUMBPRINT to sign binaries)");
}

console.log(`\n[BUILD OK] Portable build ready at: ${distDir}`);
