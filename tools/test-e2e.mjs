import { execFileSync, spawn, spawnSync } from "node:child_process";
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

const SHELLTRAP_REG = "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\OpenUninstallE2EShellTrap";
const SHELLTRAP_DIR = path.join(SANDBOX_ROOT, "ShellTrapApp");
const LOCKED_DIR = path.join(LOCAL_APPDATA, "OpenUninstall E2E LockedApp");
const CONFLICT_DIR = path.join(LOCAL_APPDATA, "OpenUninstall E2E ConflictApp");
const AUDIT_DIR = path.join(SANDBOX_ROOT, "logs");

const E2E_ENV = {
  ...process.env,
  OU_TRASH_ROOT: path.join(SANDBOX_ROOT, "trash"),
  OU_BACKUP_ROOT: path.join(SANDBOX_ROOT, "backups"),
  OU_LOGS_ROOT: AUDIT_DIR,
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

function regAdd(regKey, valName, valType, data) {
  const res = spawnSync("reg.exe", ["add", regKey, "/v", valName, "/t", valType, "/d", data, "/f"], {
    encoding: "utf8",
  });
  assert.equal(res.status, 0, `reg add failed: ${res.stderr}`);
}

function cleanupAll() {
  for (const rk of [UNINST_REG, RESIDUE_REG, SHELLTRAP_REG]) {
    spawnSync("reg.exe", ["delete", rk, "/f"], { stdio: "ignore" });
  }
  for (const d of [RESIDUE_DIR, LOCKED_DIR, CONFLICT_DIR, SANDBOX_ROOT]) {
    fs.rmSync(d, { recursive: true, force: true });
  }
}

function spawnPowerShellReady(script) {
  return new Promise((resolve, reject) => {
    const child = spawn("powershell.exe", ["-NoProfile", "-Command", script], {
      stdio: ["pipe", "pipe", "pipe"],
    });
    let stderr = "";
    let resolved = false;
    const timer = setTimeout(() => {
      if (!resolved) {
        child.kill();
        reject(new Error(`Timed out waiting for helper PowerShell READY. STDERR: ${stderr}`));
      }
    }, 10000);

    child.stdout.on("data", (chunk) => {
      if (!resolved && chunk.toString("utf8").includes("READY")) {
        resolved = true;
        clearTimeout(timer);
        resolve(child);
      }
    });
    child.stderr.on("data", (chunk) => {
      stderr += chunk.toString("utf8");
    });
    child.on("error", (err) => {
      if (!resolved) {
        resolved = true;
        clearTimeout(timer);
        reject(err);
      }
    });
    child.on("exit", (code) => {
      if (!resolved) {
        resolved = true;
        clearTimeout(timer);
        reject(new Error(`Helper PowerShell exited early (${code}). STDERR: ${stderr}`));
      }
    });
  });
}

function stopChild(child) {
  return new Promise((resolve) => {
    if (child.exitCode !== null) return resolve();
    const timer = setTimeout(() => {
      try { child.kill(); } catch {}
      resolve();
    }, 5000);
    child.once("exit", () => {
      clearTimeout(timer);
      resolve();
    });
    try {
      child.stdin.write("EXIT\n");
      child.stdin.end();
    } catch {
      try { child.kill(); } catch {}
    }
  });
}

console.log("[E2E] Compiling real NSIS fixture...");
fs.mkdirSync(path.join(ROOT, "out"), { recursive: true });
assert.ok(fs.existsSync(NSIS_EXE), `makensis.exe not found at ${NSIS_EXE}`);
execFileSync(NSIS_EXE, ["/INPUTCHARSET", "UTF8", "/V2", NSI_SCRIPT], { stdio: "inherit" });
assert.ok(fs.existsSync(SETUP_EXE), "fixture-v2-setup.exe was not built");

const ROUNDS = 2;
try {
  // =========================================================================
  // SCENARIO 1: 2 Rounds of Real NSIS Install -> Uninstall -> Junk -> Rollback + Audit Log
  // =========================================================================
  for (let round = 1; round <= ROUNDS; round++) {
    console.log(`\n========== SCENARIO 1 (NSIS ROUND ${round}/${ROUNDS}) ==========`);
    cleanupAll();

    console.log("[1/7] Installing NSIS fixture...");
    execFileSync(SETUP_EXE, ["/S"], { stdio: "inherit" });
    assert.ok(fs.existsSync(path.join(INSTALL_DIR, "Uninstall.exe")), "Uninstall.exe missing after install");
    assert.ok(fs.existsSync(RESIDUE_FILE), "Residue file missing after install");
    const originalResidueBytes = fs.readFileSync(RESIDUE_FILE);
    assert.ok(originalResidueBytes.length > 0, "Residue file empty");
    assert.ok(regExists(UNINST_REG), "Uninstall registry key missing");
    assert.ok(regExists(RESIDUE_REG), "Residue registry key missing");

    console.log("[2/7] Checking oucli list detection...");
    const listOut = JSON.parse(runCli(["list", "--search", "OpenUninstall V2 Fixture", "--json"]).stdout);
    assert.equal(listOut.count, 1, "Expected exactly 1 fixture entry");
    assert.equal(listOut.items[0].name, "OpenUninstall V2 Fixture");
    assert.equal(listOut.items[0].uninstallerKind, "NSIS", "Expected NSIS detection");
    console.log(`      Detected: ${listOut.items[0].name} [${listOut.items[0].source} / ${listOut.items[0].uninstallerKind}]`);

    console.log("[3/7] Verifying SafetyGate blocks --apply without --allow-real...");
    const blocked = runCli(["uninstall", "--target", "OpenUninstall V2 Fixture", "--apply", "--json"], 3);
    const blockedJson = JSON.parse(blocked.stdout);
    assert.equal(blockedJson.ok, false);
    assert.ok(regExists(UNINST_REG), "Blocked uninstall must not modify registry");

    console.log("[4/7] Running real NSIS silent uninstall + Job Object wait...");
    const uninst = JSON.parse(
      runCli(["uninstall", "--target", "OpenUninstall V2 Fixture", "--apply", "--allow-real", "--silent", "--json"]).stdout
    );
    assert.equal(uninst.ok, true, `Uninstall failed: ${JSON.stringify(uninst)}`);
    assert.ok(uninst.result.backupPath && fs.existsSync(uninst.result.backupPath), "Pre-uninstall regbak missing");
    assert.equal(regExists(UNINST_REG), false, "Uninstall key should be gone after NSIS uninstall");
    assert.equal(fs.existsSync(path.join(INSTALL_DIR, "Uninstall.exe")), false, "Uninstall.exe still exists (Job Object wait failed)");
    assert.ok(fs.existsSync(RESIDUE_FILE), "Intentional residue file should still exist");
    assert.ok(regExists(RESIDUE_REG), "Intentional residue reg key should still exist");
    console.log(`      Uninstalled cleanly! Backup: ${uninst.result.backupPath}`);

    console.log("[5/7] Scanning leftovers via BCUninstaller JunkManager...");
    const junk = JSON.parse(runCli(["residue", "--target", "OpenUninstall V2 Fixture", "--json"]).stdout);
    assert.ok(junk.count >= 2, `Expected >=2 junk items, got ${junk.count}: ${JSON.stringify(junk.items)}`);
    const hasDir = junk.items.some((j) => j.path.toLowerCase() === RESIDUE_DIR.toLowerCase());
    const hasReg = junk.items.some((j) => j.kind === "regKey" && j.path.toLowerCase().includes("openuninstall v2 fixture"));
    assert.ok(hasDir, `BCU JunkManager did not detect residue dir ${RESIDUE_DIR}`);
    assert.ok(hasReg, `BCU JunkManager did not detect residue reg key ${RESIDUE_REG}`);
    console.log(`      Found ${junk.count} junk items (including CJK dir + multi-type registry key)`);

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

    console.log("[7/7] Verifying dry-run, lossless rollback & audit.jsonl...");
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

    const auditFile = path.join(AUDIT_DIR, "audit.jsonl");
    assert.ok(fs.existsSync(auditFile), "audit.jsonl missing after E2E operations!");
    const auditEntries = fs.readFileSync(auditFile, "utf8").trim().split(/\r?\n/).map((l) => JSON.parse(l));
    assert.ok(auditEntries.some((e) => e.action === "uninstall"), "audit.jsonl missing uninstall entry");
    assert.ok(auditEntries.some((e) => e.action === "cleanJunk"), "audit.jsonl missing cleanJunk entry");
    assert.ok(auditEntries.some((e) => e.action === "restore"), "audit.jsonl missing restore entry");
    console.log(`      Round ${round} PASSED 100% (NSIS -> backup -> JobObject -> BCU junk -> trash -> restore -> audit.jsonl)!`);
  }

  // =========================================================================
  // SCENARIO 2: Dangerous PowerShell/CMD Uninstaller Intercepted -> Safe Rollback Trash
  // =========================================================================
  console.log("\n========== SCENARIO 2 (DANGEROUS SHELL INTERCEPTION -> SAFE ROLLBACK) ==========");
  cleanupAll();
  const payloadFile = path.join(SHELLTRAP_DIR, "important_app.dat");
  fs.mkdirSync(SHELLTRAP_DIR, { recursive: true });
  fs.writeFileSync(payloadFile, "SAFE_INTERCEPT_PAYLOAD_V2", "utf8");
  regAdd(SHELLTRAP_REG, "DisplayName", "REG_SZ", "OpenUninstall E2E ShellTrap");
  regAdd(SHELLTRAP_REG, "Publisher", "REG_SZ", "OpenUninstall QA");
  regAdd(SHELLTRAP_REG, "InstallLocation", "REG_SZ", SHELLTRAP_DIR);
  regAdd(
    SHELLTRAP_REG,
    "UninstallString",
    "REG_SZ",
    `powershell.exe -NoProfile -Command "Remove-Item -Recurse -Force '${SHELLTRAP_DIR}'"`
  );

  const shellUninst = JSON.parse(
    runCli(["uninstall", "--target", "OpenUninstall E2E ShellTrap", "--apply", "--allow-real", "--silent", "--json"]).stdout
  );
  assert.equal(shellUninst.ok, true, `ShellTrap uninstall failed: ${JSON.stringify(shellUninst)}`);
  assert.equal(fs.existsSync(SHELLTRAP_DIR), false, "InstallDir should be moved to rollback trash");
  assert.equal(regExists(SHELLTRAP_REG), false, "Uninstall reg key should be deleted after backup");
  // Verify trash batch manifest exists (proof it was intercepted to rollback trash, NOT permanently deleted by PowerShell!)
  const trashDirs = fs.readdirSync(E2E_ENV.OU_TRASH_ROOT).filter((d) => d.includes("OpenUninstall E2E ShellTrap"));
  assert.equal(trashDirs.length, 1, `Expected 1 rollback trash batch for ShellTrap, found ${trashDirs.length}`);
  const shellManifest = path.join(E2E_ENV.OU_TRASH_ROOT, trashDirs[0], "manifest.json");
  assert.ok(fs.existsSync(shellManifest), "ShellTrap manifest.json missing!");
  const shellRestore = JSON.parse(runCli(["restore", "--in", shellManifest, "--apply", "--allow-real", "--json"]).stdout);
  assert.equal(shellRestore.ok, true, `ShellTrap restore failed: ${JSON.stringify(shellRestore)}`);
  assert.equal(fs.readFileSync(payloadFile, "utf8"), "SAFE_INTERCEPT_PAYLOAD_V2");
  console.log("      Scenario 2 PASSED 100% (PowerShell Remove-Item intercepted -> rollback trash -> lossless restore)!");

  // =========================================================================
  // SCENARIO 3: Same-Volume Locked File Leaves Sibling Files 100% Intact
  // =========================================================================
  console.log("\n========== SCENARIO 3 (SAME-VOLUME LOCKED FILE ATOMIC INTEGRITY) ==========");
  const unlockedSibling = path.join(LOCKED_DIR, "keep_me_intact.dat");
  const lockedExe = path.join(LOCKED_DIR, "running_mock.exe");
  fs.mkdirSync(LOCKED_DIR, { recursive: true });
  fs.writeFileSync(unlockedSibling, "SIBLING_MUST_SURVIVE", "utf8");
  fs.writeFileSync(lockedExe, "MOCK_RUNNING_BINARY", "utf8");

  const lockScript = `
    $fs = [System.IO.File]::Open('${lockedExe.replace(/'/g, "''")}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    [Console]::Out.WriteLine('READY')
    [Console]::Out.Flush()
    [Console]::In.ReadLine() | Out-Null
    $fs.Dispose()
  `;
  const locker = await spawnPowerShellReady(lockScript);
  try {
    const lockedClean = runCli(["clean", "--target", "OpenUninstall E2E LockedApp", "--apply", "--allow-real", "--json"], 1);
    const lockedJson = JSON.parse(lockedClean.stdout);
    assert.equal(lockedJson.ok, false, "Locked same-volume directory clean must fail cleanly");
    assert.equal(fs.existsSync(unlockedSibling), true, "Unlocked sibling file was destroyed by partial fallback!");
    assert.equal(fs.readFileSync(unlockedSibling, "utf8"), "SIBLING_MUST_SURVIVE");
    assert.equal(fs.existsSync(lockedExe), true, "Locked file should remain untouched");
    console.log("      Scenario 3 PASSED 100% (same-volume locked dir aborted atomically, sibling file 100% intact)!");
  } finally {
    await stopChild(locker);
  }

  // =========================================================================
  // SCENARIO 4: Restore Conflict Protection (Refuses Overwriting Newly Created File)
  // =========================================================================
  console.log("\n========== SCENARIO 4 (RESTORE CONFLICT NO-OVERWRITE PROTECTION) ==========");
  const conflictFile = path.join(CONFLICT_DIR, "settings.json");
  fs.mkdirSync(CONFLICT_DIR, { recursive: true });
  fs.writeFileSync(conflictFile, '{"version": 1}', "utf8");

  const confClean = JSON.parse(
    runCli(["clean", "--target", "OpenUninstall E2E ConflictApp", "--apply", "--allow-real", "--json"]).stdout
  );
  assert.equal(confClean.ok, true, `ConflictApp clean failed: ${JSON.stringify(confClean)}`);
  assert.ok(fs.existsSync(confClean.manifestPath), "ConflictApp manifest missing");
  assert.equal(fs.existsSync(CONFLICT_DIR), false);

  // User reinstalls app & creates brand-new settings.json at original location
  fs.mkdirSync(CONFLICT_DIR, { recursive: true });
  fs.writeFileSync(conflictFile, '{"version": 2, "mustNotOverwrite": true}', "utf8");

  const confRestore = runCli(["restore", "--in", confClean.manifestPath, "--apply", "--allow-real", "--json"], 1);
  const confRestoreJson = JSON.parse(confRestore.stdout);
  assert.equal(confRestoreJson.ok, false, "Restore must report conflict failure when non-empty target exists");
  assert.equal(fs.readFileSync(conflictFile, "utf8"), '{"version": 2, "mustNotOverwrite": true}');
  console.log("      Scenario 4 PASSED 100% (restore skipped non-empty conflict and preserved new file + backup)!");

  // =========================================================================
  // SCENARIO 5: Cross-Process Global Named Mutex Prevents Concurrent Mutations
  // =========================================================================
  console.log("\n========== SCENARIO 5 (CROSS-PROCESS GLOBAL MUTEX LOCK) ==========");
  const mutexScript = `
    $m = New-Object System.Threading.Mutex($false, 'Local\\OpenUninstall.GlobalMutationLock')
    if (-not $m.WaitOne(5000)) { throw 'Could not acquire global mutex' }
    [Console]::Out.WriteLine('READY')
    [Console]::Out.Flush()
    [Console]::In.ReadLine() | Out-Null
    $m.ReleaseMutex()
    $m.Dispose()
  `;
  const mutexHolder = await spawnPowerShellReady(mutexScript);
  try {
    const blockedByMutex = runCli(["restore", "--in", confClean.manifestPath, "--allow-real", "--json"], 4);
    const mutexJson = JSON.parse(blockedByMutex.stdout);
    assert.equal(mutexJson.ok, false);
    assert.match(mutexJson.error, /另一个 OpenUninstall/);
  } finally {
    await stopChild(mutexHolder);
  }
  // Once holder exits, CLI can immediately acquire mutex again (here conflict dry-run returns exit 1 with conflict details, NOT exit 4!)
  const afterMutex = runCli(["restore", "--in", confClean.manifestPath, "--allow-real", "--json"], 1);
  const afterMutexJson = JSON.parse(afterMutex.stdout);
  assert.doesNotMatch(afterMutexJson.error || "", /另一个 OpenUninstall/);
  console.log("      Scenario 5 PASSED 100% (cross-process global Mutex blocked concurrent CLI mutation & recovered cleanly)!");
} finally {
  cleanupAll();
}

console.log("\nALL 5 E2E SCENARIOS PASSED AND SANDBOX CLEANED!");
