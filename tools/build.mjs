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

// 1. Build modern React + Tailwind frontend
run("pnpm", ["install", "--frozen-lockfile"], path.join(ROOT, "web"));
run("pnpm", ["build"], path.join(ROOT, "web"));

// 2. One MSBuild graph keeps the host and CLI on the same Core and BCU build.
// The package checks below still compare every shared dependency by content.
run("dotnet", ["build", "OpenUninstall.sln", "-c", "Release", "-p:Platform=x64", "-m:1", "--nologo", "-v", "minimal"]);

// 3. Build in a new directory. A failed build cannot remove the last usable copy.
const outputRoot = path.join(ROOT, "out");
const destination = process.argv.includes("--candidate")
  ? path.join(outputRoot, "OpenUninstall-candidate")
  : path.join(ROOT, "dist", "OpenUninstall");
for (const dir of [outputRoot, path.dirname(destination)]) {
  fs.mkdirSync(dir, { recursive: true });
  if (fs.lstatSync(dir).isSymbolicLink() || path.relative(fs.realpathSync.native(ROOT), fs.realpathSync.native(dir)) !== path.relative(ROOT, dir))
    throw new Error("Unexpected output redirection: " + dir);
}
const distDir = fs.mkdtempSync(path.join(outputRoot, ".pack-"));
const tfm = "net8.0-windows10.0.18362.0";
const hostOut = path.join(ROOT, "src", "OpenUninstall.Host", "bin", "x64", "Release", tfm);
const cliOut = path.join(ROOT, "src", "OpenUninstall.Cli", "bin", "x64", "Release", tfm);
const helpersOut = path.join(ROOT, "third_party", "bcu", "bin", "Release", "x64");
const webOut = path.join(ROOT, "web", "dist");
const copyFile = (from, relative) => {
  const file = path.join(from, relative);
  if (!fs.lstatSync(file).isFile()) throw new Error("Missing build output: " + relative);
  const dest = path.join(distDir, relative);
  fs.mkdirSync(path.dirname(dest), { recursive: true });
  fs.copyFileSync(file, dest, fs.constants.COPYFILE_EXCL);
};
const entryPoints = [[hostOut, "OpenUninstall"], [cliOut, "oucli"],
    ...["StoreAppHelper", "OculusHelper", "SteamHelper"].map(name => [helpersOut, name])];
for (const [origin, base] of entryPoints) {
  for (const suffix of [".exe", ".dll", ".deps.json", ".runtimeconfig.json"]) copyFile(origin, base + suffix);
}

// Resolve every entry point from its own clean build manifest. A plain DLL
// and its runtimes/win implementation are distinct, even with the same name.
const dependencies = new Map();
for (const [origin, base] of entryPoints) {
  const deps = JSON.parse(fs.readFileSync(path.join(distDir, base + ".deps.json"), "utf8"));
  for (const group of Object.values(deps.targets[deps.runtimeTarget.name])) {
    for (const type of ["runtime", "native", "resources", "runtimeTargets"]) {
      for (const [asset, details] of Object.entries(group[type] ?? {})) {
        if (!asset.toLowerCase().endsWith(".dll")) continue;
        const leaf = path.basename(asset);
        const relative = type === "runtimeTargets" ? path.normalize(asset) :
          type === "resources" ? path.join(details.locale, leaf) : leaf;
        if (path.isAbsolute(relative) || relative.split(path.sep).some(s => s === ".." || s.includes(":")))
          throw new Error("Invalid dependency path " + relative);
        const input = path.join(origin, relative);
        const key = relative.toLowerCase();
        if (!fs.lstatSync(input).isFile() ||
            fs.realpathSync.native(input).toLowerCase() !== path.resolve(input).toLowerCase())
          throw new Error("Missing or redirected runtime dependency for " + base + " " + relative);
        const prior = dependencies.get(key);
        if (prior && !fs.readFileSync(input).equals(fs.readFileSync(prior)))
          throw new Error("Incompatible dependency for " + base + " " + relative);
        if (!prior && !fs.existsSync(path.join(distDir, relative))) copyFile(origin, relative);
        dependencies.set(key, input);
      }
    }
  }
}
if (dependencies.has("objectlistview.dll")) throw new Error("Unexpected legacy UI dependency");
console.log("[DEPS] Verified " + dependencies.size + " DLL paths across " + entryPoints.length + " applications");
for (const file of ["OpenUninstall.Core.dll", "UninstallTools.dll", "KlocTools.dll",
                    "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.Wpf.dll",
                    "runtimes/win/lib/net8.0/System.Management.dll", "runtimes/win-x64/native/WebView2Loader.dll"])
  if (!fs.existsSync(path.join(distDir, file))) throw new Error("Missing portable dependency: " + file);

fs.cpSync(webOut, path.join(distDir, "wwwroot"), { recursive: true, filter: file => {
  if (fs.lstatSync(file).isSymbolicLink()) throw new Error("Unexpected web build link");
  return fs.statSync(file).isDirectory() || /\.(html|js|css|ico|svg|woff2?|png|webp)$/i.test(file);
}});
for (const file of ["index.html", "favicon.ico", "favicon.svg"])
  if (!fs.existsSync(path.join(distDir, "wwwroot", file))) throw new Error("Web build incomplete: " + file);
for (const doc of ["LICENSE", "NOTICE", "THIRD_PARTY.md", "README.md", "SECURITY.md"]) copyFile(ROOT, doc);
fs.copyFileSync(path.join(ROOT, "third_party", "bcu", "Licence.txt"), path.join(distDir, "BCU-LICENSE.txt"));
const notices = path.join(ROOT, "third_party", "notices");
if (!fs.lstatSync(notices).isDirectory() || fs.realpathSync.native(notices) !== notices)
  throw new Error("Invalid notice directory");
const licenses = fs.readdirSync(notices, { withFileTypes: true });
if (licenses.length !== 19 || !licenses.some(file => file.name === "BCU-NOTICE.txt"))
  throw new Error("Incomplete third-party license set");
for (const file of licenses) {
  if (!file.isFile() || !/^[A-Za-z0-9.-]+\.txt$/.test(file.name) || !fs.statSync(path.join(notices, file.name)).size)
    throw new Error("Unexpected file in third-party notices");
  copyFile(path.join(ROOT, "third_party"), "notices/" + file.name);
}

// 5. Optional local Authenticode signing when OU_SIGN_THUMBPRINT is provided
const signtool = findSignTool();
if (SIGN_THUMBPRINT && !process.env.OU_NO_SIGN) {
  if (!signtool) throw new Error("Requested Authenticode signing tool is unavailable");
  for (const bin of ["OpenUninstall.exe", "oucli.exe"]) {
    const target = path.join(distDir, bin);
    const res = spawnSync(signtool, ["sign", "/sha1", SIGN_THUMBPRINT, "/fd", "SHA256", target], {
      encoding: "utf8",
    });
    if (res.status === 0) {
      console.log(`[SIGN] Signed ${bin}`);
    } else {
      throw new Error(`[SIGN] Failed signing ${bin} (exit ${res.status})`);
    }
  }
} else {
  console.log("[SIGN] Skipped Authenticode signing (set OU_SIGN_THUMBPRINT to sign binaries)");
}

let previous;
if (fs.existsSync(destination)) {
  const st = fs.lstatSync(destination);
  if (!st.isDirectory() || st.isSymbolicLink() || !fs.existsSync(path.join(destination, "OpenUninstall.exe")))
    throw new Error("Refusing to replace an unexpected output directory");
  previous = path.join(outputRoot, "previous-" + path.basename(destination) + "-" + crypto.randomUUID());
  fs.renameSync(destination, previous);
}
try {
  fs.renameSync(distDir, destination);
} catch (error) {
  if (previous && !fs.existsSync(destination)) fs.renameSync(previous, destination);
  throw error;
}
if (previous) console.log("[BACKUP] Previous build retained at: " + previous);
console.log("\n[BUILD OK] Portable build ready at: " + destination);
