import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import assert from "node:assert/strict";

const ROOT = path.resolve(import.meta.dirname, "..");
const CLI = path.join(ROOT, "src", "OpenUninstall.Cli", "bin", "x64", "Release", "net8.0-windows10.0.18362.0", "oucli.exe");
const NSIS_EXE = "C:\\Program Files (x86)\\NSIS\\makensis.exe";
const NSI_SCRIPT = path.join(ROOT, "tools", "fixture-nsis", "fixture.nsi");
const SETUP_EXE = path.join(ROOT, "out", "fixture-v2-setup.exe");

const LOCAL_APPDATA = process.env.LOCALAPPDATA;
assert.ok(LOCAL_APPDATA, "LOCALAPPDATA env missing");

const SANDBOX_ROOT = path.join(LOCAL_APPDATA, "OpenUninstall", "sandbox", "e2e-v2");
const INSTALL_DIR = path.join(SANDBOX_ROOT, "FixtureApp");
const RESIDUE_DIR = path.join(LOCAL_APPDATA, "OpenUninstall V2 Fixture");
const RESIDUE_FILE = path.join(RESIDUE_DIR, "缓存目录", "用户数据.dat");
const UNINST_REG = "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\OpenUninstallV2Fixture";
const RESIDUE_REG = "HKCU\\Software\\OpenUninstall V2 Fixture";

const E2E_ENV = {
  ...process.env,
  OU_TRASH_ROOT: path.join(SANDBOX_ROOT, "trash"),
  OU_BACKUP_ROOT: path.join(SANDBOX_ROOT, "backups"),
};

function runCli(args, expectStatus = 0) {
  const res = spawnSync(CLI, args, { env: E2E_ENV, encoding: "utf8" });
  if (expectStatus !== null && res.status !== expectStatus) {
    throw new Error(
      `oucli ${args.join(" ")} exited ${res.status} (expected ${expectStatus})\nSTDOUT: ${res.stdout}\nSTDERR: ${res.stderr}`
    );
  }
  return res;
}

function regExists(regKey) {
  const res = spawnSync("reg.exe", ["query", regKey], { encoding: "utf8" });
  return res.status === 0;
}

function regQueryValue(regKey, valName) {
  const res = spawnSync("reg.exe", ["query", regKey, "/v", valName], { encoding: "utf8" });
  return res.status === 0 ? res.stdout : "";
}

function cleanupAll() {
  spawnSync("reg.exe", ["delete", UNINST_REG, "/f"], { stdio: "ignore" });
  spawnSync("reg.exe", ["delete", RESIDUE_REG, "/f"], { stdio: "ignore" });
  fs.rmSync(RESIDUE_DIR, { recursive: true, force: true });
  fs.rmSync(SANDBOX_ROOT, { recursive: true, force: true });
}

console.log("[E2E] Compiling real NSIS fixture...");
fs.mkdirSync(path.join(ROOT, "out"), { recursive: true });
assert.ok(fs.existsSync(NSIS_EXE), `makensis.exe not found at ${NSIS_EXE}`);
execFileSync(NSIS_EXE, ["/INPUTCHARSET", "UTF8", "/V2", NSI_SCRIPT], { stdio: "inherit" });
assert.ok(fs.existsSync(SETUP_EXE), "fixture-v2-setup.exe was not built");

const ROUNDS = 2;
try {
  for (let round = 1; round <= ROUNDS; round++) {
    console.log(`\n========== E2E ROUND ${round}/${ROUNDS} ==========`);
    cleanupAll();

    // 1. Run real NSIS installer silently
    console.log("[1/7] Installing NSIS fixture...");
    execFileSync(SETUP_EXE, ["/S"], { stdio: "inherit" });
    assert.ok(fs.existsSync(path.join(INSTALL_DIR, "Uninstall.exe")), "Uninstall.exe missing after install");
    assert.ok(fs.existsSync(RESIDUE_FILE), "Residue file missing after install");
    const originalResidueBytes = fs.readFileSync(RESIDUE_FILE);
    assert.ok(originalResidueBytes.length > 0, "Residue file empty");
    assert.ok(regExists(UNINST_REG), "Uninstall registry key missing");
    assert.ok(regExists(RESIDUE_REG), "Residue registry key missing");

    // 2. Verify BCU v6.3 enumerates fixture & detects NSIS
    console.log("[2/7] Checking oucli list detection...");
    const listOut = JSON.parse(runCli(["list", "--search", "OpenUninstall V2 Fixture", "--json"]).stdout);
    assert.equal(listOut.count, 1, "Expected exactly 1 fixture entry");
    assert.equal(listOut.items[0].name, "OpenUninstall V2 Fixture");
    assert.equal(listOut.items[0].uninstallerKind, "NSIS", "Expected NSIS detection");
    console.log(`      Detected: ${listOut.items[0].name} [${listOut.items[0].source} / ${listOut.items[0].uninstallerKind}]`);

    // 3. Verify SafetyGate rejects --apply without --allow-real on HKCU real key
    console.log("[3/7] Verifying SafetyGate blocks --apply without --allow-real...");
    const blocked = runCli(["uninstall", "--target", "OpenUninstall V2 Fixture", "--apply", "--json"], 3);
    const blockedJson = JSON.parse(blocked.stdout);
    assert.equal(blockedJson.ok, false);
    assert.ok(regExists(UNINST_REG), "Blocked uninstall must not modify registry");

    // 4. Execute real uninstall via Win32 Job Object + lossless pre-uninstall backup
    console.log("[4/7] Running real NSIS silent uninstall + Job Object wait...");
    const uninst = JSON.parse(
      runCli(["uninstall", "--target", "OpenUninstall V2 Fixture", "--apply", "--allow-real", "--silent", "--json"]).stdout
    );
    assert.equal(uninst.ok, true, `Uninstall failed: ${JSON.stringify(uninst)}`);
    assert.ok(uninst.result.backupPath && fs.existsSync(uninst.result.backupPath), "Pre-uninstall regbak missing");
    assert.equal(regExists(UNINST_REG), false, "Uninstall key should be gone after NSIS uninstall");
    // NSIS Au_.exe child fork should have already cleaned Uninstall.exe before Job Object returned!
    assert.equal(fs.existsSync(path.join(INSTALL_DIR, "Uninstall.exe")), false, "Uninstall.exe still exists (Job Object wait failed)");
    assert.ok(fs.existsSync(RESIDUE_FILE), "Intentional residue file should still exist");
    assert.ok(regExists(RESIDUE_REG), "Intentional residue reg key should still exist");
    console.log(`      Uninstalled cleanly! Backup: ${uninst.result.backupPath}`);

    // 5. Run BCU JunkManager scan & verify both file + registry residue are detected
    console.log("[5/7] Scanning leftovers via BCUninstaller JunkManager...");
    const junk = JSON.parse(runCli(["residue", "--target", "OpenUninstall V2 Fixture", "--json"]).stdout);
    assert.ok(junk.count >= 2, `Expected >=2 junk items, got ${junk.count}: ${JSON.stringify(junk.items)}`);
    const hasDir = junk.items.some((j) => j.path.toLowerCase() === RESIDUE_DIR.toLowerCase());
    const hasReg = junk.items.some((j) => j.kind === "regKey" && j.path.toLowerCase().includes("openuninstall v2 fixture"));
    assert.ok(hasDir, `BCU JunkManager did not detect residue dir ${RESIDUE_DIR}`);
    assert.ok(hasReg, `BCU JunkManager did not detect residue reg key ${RESIDUE_REG}`);
    console.log(`      Found ${junk.count} junk items (including CJK dir + multi-type registry key)`);

    // 6. Clean leftovers safely into isolated manifest.json trash batch
    console.log("[6/7] Cleaning leftovers safely to rollback trash batch...");
    const clean = JSON.parse(
      runCli(["clean", "--target", "OpenUninstall V2 Fixture", "--apply", "--allow-real", "--json"]).stdout
    );
    assert.equal(clean.ok, true, `Clean failed: ${JSON.stringify(clean)}`);
    assert.ok(clean.deleted >= 2, `Expected >=2 deleted items, got ${clean.deleted}`);
    assert.ok(fs.existsSync(clean.manifestPath), "Batch manifest.json missing");
    assert.equal(fs.existsSync(RESIDUE_DIR), false, "Residue dir should be moved to trash");
    assert.equal(regExists(RESIDUE_REG), false, "Residue reg key should be deleted");
    console.log(`      Cleaned ${clean.deleted} items -> ${clean.manifestPath}`);

    // 7. Dry-run + Real restore of BOTH batch manifest AND pre-uninstall regbak
    console.log("[7/7] Verifying dry-run & full lossless rollback restore...");
    const dryRes = JSON.parse(runCli(["restore", "--in", clean.manifestPath, "--allow-real", "--json"]).stdout);
    assert.equal(dryRes.ok, true);
    assert.equal(dryRes.dryRun, true);
    assert.equal(fs.existsSync(RESIDUE_DIR), false, "Dry-run must not write files");

    const realRes = JSON.parse(
      runCli(["restore", "--in", clean.manifestPath, "--apply", "--allow-real", "--json"]).stdout
    );
    assert.equal(realRes.ok, true, `Batch restore failed: ${JSON.stringify(realRes)}`);
    assert.ok(fs.existsSync(RESIDUE_FILE), "CJK residue file was not restored!");
    assert.deepEqual(fs.readFileSync(RESIDUE_FILE), originalResidueBytes, "Restored file bytes mismatch!");
    assert.ok(regExists(RESIDUE_REG), "Residue reg key was not restored!");
    assert.ok(regQueryValue(RESIDUE_REG, "DwordVal").includes("0x12345678"), "REG_DWORD mismatch after restore!");
    assert.ok(regQueryValue(RESIDUE_REG, "BinaryVal").toUpperCase().includes("DEADBEEF01020304"), "REG_BINARY mismatch after restore!");

    const regBakRes = JSON.parse(
      runCli(["restore", "--in", uninst.result.backupPath, "--apply", "--allow-real", "--json"]).stdout
    );
    assert.equal(regBakRes.ok, true, `Regbak restore failed: ${JSON.stringify(regBakRes)}`);
    assert.ok(regExists(UNINST_REG), "Uninstall registry key was not restored!");
    console.log(`      Round ${round} PASSED 100% (NSIS detect -> backup -> JobObject wait -> BCU junk -> safe trash -> lossless restore)!`);
  }
} finally {
  cleanupAll();
}

console.log("\nALL E2E ROUNDS PASSED AND SANDBOX CLEANED!");
