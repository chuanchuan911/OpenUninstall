import { execFileSync, spawn, spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import assert from "node:assert/strict";

const ROOT = path.resolve(import.meta.dirname, "..");
const packageDir = path.resolve(process.env.OU_E2E_PACKAGE || path.join(ROOT, "dist", "OpenUninstall"));
const CLI = path.join(packageDir, "oucli.exe");
for (const file of [CLI, path.join(packageDir, "OpenUninstall.exe"), path.join(packageDir, "wwwroot", "index.html")])
  assert.ok(fs.statSync(file).isFile(), "Portable package missing: " + file);
const NSIS_EXE = process.env.NSIS_EXE || "C:\\Program Files (x86)\\NSIS\\makensis.exe";
const NSI_SCRIPT = path.join(ROOT, "tools", "fixture-nsis", "fixture.nsi");
const RUN_ID = "Q" + crypto.randomUUID().replaceAll("-", "").slice(0, 18);
const SETUP_EXE = path.join(ROOT, "out", "fixture-" + RUN_ID + "-setup.exe");
const APP = "OpenUninstall V2 Fixture " + RUN_ID;
const SHELL_APP = "OpenUninstall E2E ShellTrap " + RUN_ID;
const LOCKED = "OpenUninstall E2E LockedApp " + RUN_ID;
const CONFLICT = "OpenUninstall E2E ConflictApp " + RUN_ID;
const LOCAL_APPDATA = process.env.LOCALAPPDATA;
assert.ok(LOCAL_APPDATA && path.isAbsolute(LOCAL_APPDATA), "LOCALAPPDATA env missing");
const SANDBOX_ROOT = path.join(LOCAL_APPDATA, "OpenUninstall", "sandbox", "e2e-" + RUN_ID);
const INSTALL_DIR = path.join(SANDBOX_ROOT, "FixtureApp");
const RESIDUE_DIR = path.join(LOCAL_APPDATA, APP);
const RESIDUE_FILE = path.join(RESIDUE_DIR, "缓存目录", "用户数据.dat");
const ARP_ROOT = "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\";
const UNINST_REG = ARP_ROOT + "OpenUninstallV2Fixture" + RUN_ID;
const RESIDUE_REG = "HKCU\\Software\\" + APP;
const DUPLICATE_REG = ARP_ROOT + "OpenUninstallTwin" + RUN_ID;
const SHELLTRAP_REG = ARP_ROOT + "OpenUninstallE2EShellTrap" + RUN_ID;
const SHELLTRAP_DIR = path.join(SANDBOX_ROOT, "ShellTrapApp");
const LOCKED_DIR = path.join(LOCAL_APPDATA, LOCKED);
const CONFLICT_DIR = path.join(LOCAL_APPDATA, CONFLICT);
const AUDIT_DIR = path.join(SANDBOX_ROOT, "logs");
const ALL_KEYS = [UNINST_REG, RESIDUE_REG, SHELLTRAP_REG, DUPLICATE_REG];
const REG = path.join(process.env.SystemRoot, "System32", "reg.exe");

const E2E_ENV = {
  ...process.env,
  OU_DATA_ROOT: path.join(SANDBOX_ROOT, "data"),
  OU_TRASH_ROOT: path.join(SANDBOX_ROOT, "trash"),
  OU_BACKUP_ROOT: path.join(SANDBOX_ROOT, "backups"),
  OU_LOGS_ROOT: AUDIT_DIR,
};

function runCli(args, expectStatus = 0) {
  const res = spawnSync(CLI, args, { env: E2E_ENV, encoding: "utf8", windowsHide: true, timeout: 180000 });
  if (res.error) throw res.error;
  if (expectStatus !== null && res.status !== expectStatus) {
    throw new Error(
      `oucli ${args.join(" ")} exited ${res.status} (expected ${expectStatus})\nSTDOUT: ${res.stdout}\nSTDERR: ${res.stderr}`
    );
  }
  return res;
}

function regExists(regKey) {
  const res = spawnSync(REG, ["query", regKey], { encoding: "utf8", windowsHide: true });
  if (res.error || ![0, 1].includes(res.status)) throw res.error ?? new Error("Cannot query fixture key");
  return res.status === 0;
}

function regQueryValue(regKey, valName) {
  const res = spawnSync(REG, ["query", regKey, "/v", valName], { encoding: "utf8", windowsHide: true });
  return res.status === 0 ? res.stdout : "";
}

function regAdd(regKey, valName, valType, data) {
  const res = spawnSync(REG, ["add", regKey, "/v", valName, "/t", valType, "/d", data, "/f"], {
    encoding: "utf8",
  });
  assert.equal(res.status, 0, `reg add failed: ${res.stderr}`);
}

function cleanupAll() {
  for (const rk of ALL_KEYS) {
    assert.ok(rk.endsWith(RUN_ID));
    if (regExists(rk)) {
      execFileSync(REG, ["delete", rk, "/f"], { stdio: "ignore" });
      assert.ok(!regExists(rk), "Fixture key still present");
    }
  }
  for (const d of [RESIDUE_DIR, LOCKED_DIR, CONFLICT_DIR, SANDBOX_ROOT]) {
    assert.ok(path.basename(d).endsWith(RUN_ID));
    if (fs.existsSync(d)) {
      assert.equal(fs.lstatSync(d).isSymbolicLink(), false, "Unexpected reparse point at fixture root");
      const actual = fs.realpathSync.native(d).toLowerCase();
      assert.equal(actual, path.resolve(d).toLowerCase(), "Fixture is redirected");
      fs.rmSync(d, { recursive: true, maxRetries: 3 });
      assert.ok(!fs.existsSync(d));
    }
  }
}

function spawnPowerShellReady(script) {
  return new Promise((resolve, reject) => {
    const child = spawn(path.join(process.env.SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"), ["-NoProfile", "-Command", script], {
      windowsHide: true,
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

console.log("[E2E]", packageDir, RUN_ID);
for (const rk of ALL_KEYS) assert.ok(!regExists(rk));
for (const dir of [RESIDUE_DIR, LOCKED_DIR, CONFLICT_DIR, SANDBOX_ROOT, SETUP_EXE]) assert.ok(!fs.existsSync(dir));
assert.equal(fs.realpathSync.native(LOCAL_APPDATA).toLowerCase(), path.resolve(LOCAL_APPDATA).toLowerCase());
for (const parent of [path.dirname(SANDBOX_ROOT), path.dirname(path.dirname(SANDBOX_ROOT))]) {
  if (fs.existsSync(parent)) assert.equal(fs.realpathSync.native(parent).toLowerCase(), path.resolve(parent).toLowerCase());
}
console.log("[E2E] Compiling real NSIS fixture...");
fs.mkdirSync(path.join(ROOT, "out"), { recursive: true });
assert.ok(fs.existsSync(NSIS_EXE), `makensis.exe not found at ${NSIS_EXE}`);
execFileSync(NSIS_EXE, ["/INPUTCHARSET", "UTF8", "/V2", "/DRUN_ID=" + RUN_ID, NSI_SCRIPT], { stdio: "inherit" });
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
    const listOut = JSON.parse(runCli(["list", "--search", APP, "--json"]).stdout);
    assert.equal(listOut.count, 1, "Expected exactly 1 fixture entry");
    assert.equal(listOut.items[0].name, APP);
    assert.equal(listOut.items[0].uninstallerKind, "NSIS", "Expected NSIS detection");
    console.log(`      Detected: ${listOut.items[0].name} [${listOut.items[0].source} / ${listOut.items[0].uninstallerKind}]`);

    const preview = JSON.parse(runCli(["uninstall", "--id", listOut.items[0].id, "--silent", "--json"]).stdout);
    assert.equal(preview.command, listOut.items[0].silentPlan.command);
    assert.equal(preview.dryRun, true);
    assert.equal(preview.willBackupReg, true);
    assert.equal(regExists(UNINST_REG), true);
    console.log("[3/7] Verifying SafetyGate blocks --apply without --allow-real...");
    const blocked = runCli(["uninstall", "--target", APP, "--apply", "--json"], 3);
    const blockedJson = JSON.parse(blocked.stdout);
    assert.equal(blockedJson.ok, false);
    assert.ok(regExists(UNINST_REG), "Blocked uninstall must not modify registry");

    console.log("[4/7] Running real NSIS silent uninstall + Job Object wait...");
    const uninst = JSON.parse(
      runCli(["uninstall", "--target", APP, "--id", listOut.items[0].id, "--apply", "--allow-real", "--silent", "--json"]).stdout
    );
    assert.equal(uninst.ok, true, `Uninstall failed: ${JSON.stringify(uninst)}`);
    assert.ok(uninst.result.backupPath && fs.existsSync(uninst.result.backupPath), "Pre-uninstall regbak missing");
    assert.equal(regExists(UNINST_REG), false, "Uninstall key should be gone after NSIS uninstall");
    assert.match(regQueryValue(RESIDUE_REG, "ChildFinished"), /0x1/i, "NSIS child had not completed when the CLI returned");
    assert.equal(regQueryValue(RESIDUE_REG, "DeleteFailed"), "", "NSIS reported a failure deleting its own image");
    assert.equal(fs.existsSync(path.join(INSTALL_DIR, "Uninstall.exe")), false, "Uninstall.exe still exists after NSIS completion");
    assert.equal(fs.existsSync(path.join(INSTALL_DIR, "app.txt")), false, "Installed payload should be gone");
    assert.ok(fs.existsSync(RESIDUE_FILE), "Intentional residue file should still exist");
    assert.ok(regExists(RESIDUE_REG), "Intentional residue reg key should still exist");
    console.log(`      Uninstalled cleanly! Backup: ${uninst.result.backupPath}`);

    console.log("[5/7] Scanning leftovers via BCUninstaller JunkManager...");
    const junk = JSON.parse(runCli(["residue", "--target", APP, "--json"]).stdout);
    assert.ok(junk.count >= 2, `Expected >=2 junk items, got ${junk.count}: ${JSON.stringify(junk.items)}`);
    const hasDir = junk.items.some((j) => j.path.toLowerCase() === RESIDUE_DIR.toLowerCase());
    const hasReg = junk.items.some((j) => j.kind === "regKey" && j.path.toLowerCase() === RESIDUE_REG.replace("HKCU", "HKEY_CURRENT_USER").toLowerCase());
    assert.ok(hasDir, `BCU JunkManager did not detect residue dir ${RESIDUE_DIR}`);
    assert.ok(hasReg, `BCU JunkManager did not detect residue reg key ${RESIDUE_REG}`);
    console.log(`      Found ${junk.count} junk items (including CJK dir + multi-type registry key)`);

    assert.equal(junk.items.some(item => item.defaultChecked), false, "Free-text residue must remain opt-in");
    const unselected = JSON.parse(runCli(["clean", "--target", APP, "--apply", "--allow-real", "--json"]).stdout);
    assert.equal(unselected.deleted, 0);
    assert.deepEqual(fs.readFileSync(RESIDUE_FILE), originalResidueBytes);
    assert.equal(regExists(RESIDUE_REG), true);
    console.log("[6/7] Cleaning leftovers safely to rollback trash batch...");
    const clean = JSON.parse(
      runCli(["clean", "--target", APP, "--select", RESIDUE_DIR, "--select", RESIDUE_REG.replace("HKCU", "HKEY_CURRENT_USER"), "--apply", "--allow-real", "--json"]).stdout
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

    const repeat = JSON.parse(runCli(["restore", "--in", clean.manifestPath, "--apply", "--allow-real", "--json"]).stdout);
    assert.equal(repeat.ok, true);
    assert.equal(repeat.restored, 0);
    assert.deepEqual(fs.readFileSync(RESIDUE_FILE), originalResidueBytes);

    // A newer install may already have claimed this registration.
    regAdd(UNINST_REG, "DisplayVersion", "REG_SZ", "fixture-newer");
    for (const flags of [[], ["--apply"]]) {
      const conflict = JSON.parse(runCli(["restore", "--in", uninst.result.backupPath, ...flags, "--allow-real", "--json"], 1).stdout);
      assert.equal(conflict.ok, false);
      assert.ok(regQueryValue(UNINST_REG, "DisplayVersion").includes("fixture-newer"));
      assert.equal(regQueryValue(UNINST_REG, "DisplayName"), "");
      assert.ok(fs.existsSync(uninst.result.backupPath));
    }
    execFileSync(REG, ["delete", UNINST_REG, "/v", "DisplayVersion", "/f"], { windowsHide: true });
    const regBakRes = JSON.parse(
      runCli(["restore", "--in", uninst.result.backupPath, "--apply", "--allow-real", "--json"]).stdout
    );
    assert.equal(regBakRes.ok, true, `Regbak restore failed: ${JSON.stringify(regBakRes)}`);
    assert.ok(regExists(UNINST_REG), "Uninstall registry key was not restored!");

    const auditFile = path.join(AUDIT_DIR, "audit.jsonl");
    assert.ok(fs.existsSync(auditFile), "audit.jsonl missing after E2E operations!");
    const auditEntries = fs.readFileSync(auditFile, "utf8").trim().split(/\r?\n/).map((l) => JSON.parse(l));
    assert.ok(!fs.readFileSync(auditFile, "utf8").includes(RUN_ID), "Audit should exclude sample identity and paths");
    assert.ok(auditEntries.some((e) => e.action === "uninstallVerification" && e.data.ok === true), "Verification missing from audit");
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
  regAdd(SHELLTRAP_REG, "DisplayName", "REG_SZ", SHELL_APP);
  regAdd(SHELLTRAP_REG, "Publisher", "REG_SZ", "OpenUninstall QA");
  regAdd(SHELLTRAP_REG, "InstallLocation", "REG_SZ", SHELLTRAP_DIR);
  regAdd(
    SHELLTRAP_REG,
    "UninstallString",
    "REG_SZ",
    `powershell.exe -NoProfile -Command "Remove-Item -Recurse -Force '${SHELLTRAP_DIR}'"`
  );

  const shellUninst = JSON.parse(
    runCli(["uninstall", "--target", SHELL_APP, "--apply", "--allow-real", "--silent", "--json"]).stdout
  );
  assert.equal(shellUninst.ok, true, `ShellTrap uninstall failed: ${JSON.stringify(shellUninst)}`);
  assert.equal(fs.existsSync(SHELLTRAP_DIR), false, "InstallDir should be moved to rollback trash");
  assert.equal(regExists(SHELLTRAP_REG), false, "Uninstall reg key should be deleted after backup");
  // Verify trash batch manifest exists (proof it was intercepted to rollback trash, NOT permanently deleted by PowerShell!)
  const trashDirs = fs.readdirSync(E2E_ENV.OU_TRASH_ROOT).filter((d) => d.includes("OpenUninstall E2E ShellTrap"));
  assert.equal(trashDirs.length, 1, `Expected 1 rollback trash batch for ShellTrap, found ${trashDirs.length}`);
  const shellManifest = path.join(E2E_ENV.OU_TRASH_ROOT, trashDirs[0], "manifest.json");
  assert.ok(fs.existsSync(shellManifest), "ShellTrap manifest.json missing!");
  assert.equal(path.resolve(shellUninst.result.backupPath), shellManifest);
  const shellRestore = JSON.parse(runCli(["restore", "--in", shellUninst.result.backupPath, "--apply", "--allow-real", "--json"]).stdout);
  assert.equal(shellRestore.ok, true, `ShellTrap restore failed: ${JSON.stringify(shellRestore)}`);
  assert.equal(shellRestore.restored, 2);
  assert.ok(regQueryValue(SHELLTRAP_REG, "UninstallString").includes("powershell.exe"));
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
    const lockedClean = runCli(["clean", "--target", LOCKED, "--select", LOCKED_DIR, "--apply", "--allow-real", "--json"], 1);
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
    runCli(["clean", "--target", CONFLICT, "--select", CONFLICT_DIR, "--apply", "--allow-real", "--json"]).stdout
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
  for (const scope of ["Local", "Global"]) {
    const mutexHolder = await spawnPowerShellReady(mutexScript.replace("Local\\", scope + "\\"));
    try {
      const blockedByMutex = runCli(["restore", "--in", confClean.manifestPath, "--allow-real", "--json"], 4);
      const mutexJson = JSON.parse(blockedByMutex.stdout);
      assert.equal(mutexJson.ok, false);
      assert.match(mutexJson.error, /另一个 OpenUninstall/);
    } finally {
      await stopChild(mutexHolder);
    }
    // After release the original restore conflict is visible again.
    const afterMutex = runCli(["restore", "--in", confClean.manifestPath, "--allow-real", "--json"], 1);
    const afterMutexJson = JSON.parse(afterMutex.stdout);
    assert.doesNotMatch(afterMutexJson.error || "", /另一个 OpenUninstall/);
  }
  console.log("      Scenario 5 PASSED 100% (cross-process global Mutex blocked concurrent CLI mutation & recovered cleanly)!");

  console.log("\n========== SCENARIO 6 (CMD DIRECTORY REMOVAL AND REGISTRATION ROLLBACK) ==========");
  cleanupAll();
  fs.mkdirSync(SHELLTRAP_DIR, { recursive: true });
  fs.writeFileSync(payloadFile, "cmd-payload");
  const cmd = 'cmd.exe /d /c rd /s /q "' + SHELLTRAP_DIR + '"';
  regAdd(SHELLTRAP_REG, "DisplayName", "REG_SZ", SHELL_APP);
  regAdd(SHELLTRAP_REG, "Publisher", "REG_SZ", "OpenUninstall QA");
  regAdd(SHELLTRAP_REG, "InstallLocation", "REG_SZ", SHELLTRAP_DIR);
  regAdd(SHELLTRAP_REG, "UninstallString", "REG_SZ", cmd);
  const cmdPreview = JSON.parse(runCli(["uninstall", "--target", SHELL_APP, "--json"]).stdout);
  assert.equal(cmdPreview.modeLabel, "回收站接管");
  assert.doesNotMatch(cmdPreview.command, /cmd\.exe/i);
  const cmdResult = JSON.parse(runCli(["uninstall", "--target", SHELL_APP, "--id", cmdPreview.id, "--apply", "--allow-real", "--json"]).stdout);
  assert.equal(cmdResult.ok, true);
  assert.ok(!fs.existsSync(payloadFile) && !regExists(SHELLTRAP_REG));
  const cmdBatches = fs.readdirSync(E2E_ENV.OU_TRASH_ROOT);
  assert.equal(cmdBatches.length, 1);
  const cmdManifest = path.join(E2E_ENV.OU_TRASH_ROOT, cmdBatches[0], "manifest.json");
  assert.equal(path.resolve(cmdResult.result.backupPath), cmdManifest);
  const cmdRollback = JSON.parse(runCli(["restore", "--in", cmdResult.result.backupPath, "--apply", "--allow-real", "--json"]).stdout);
  assert.equal(cmdRollback.ok, true);
  assert.equal(cmdRollback.restored, 2);
  assert.equal(fs.readFileSync(payloadFile, "utf8"), "cmd-payload");
  assert.ok(regQueryValue(SHELLTRAP_REG, "UninstallString").includes("cmd.exe"));
  console.log("      Scenario 6 PASSED (cmd intercepted, both file and registration restored)");

  console.log("\n========== SCENARIO 7 (DUPLICATE DISPLAY NAME) ==========");
  cleanupAll();
  execFileSync(SETUP_EXE, ["/S"], { stdio: "inherit", windowsHide: true });
  const second = path.join(SANDBOX_ROOT, "SecondEdition");
  fs.mkdirSync(second);
  fs.copyFileSync(path.join(INSTALL_DIR, "Uninstall.exe"), path.join(second, "Uninstall.exe"));
  for (const edition of [INSTALL_DIR, second]) fs.writeFileSync(path.join(edition, "simulate-cancel"), "on");
  regAdd(DUPLICATE_REG, "DisplayName", "REG_SZ", APP);
  regAdd(DUPLICATE_REG, "DisplayVersion", "REG_SZ", "9.0.0");
  regAdd(DUPLICATE_REG, "Publisher", "REG_SZ", "OpenUninstall QA");
  regAdd(DUPLICATE_REG, "InstallLocation", "REG_SZ", second);
  regAdd(DUPLICATE_REG, "UninstallString", "REG_SZ", '"' + path.join(second, "Uninstall.exe") + '"');
  const duplicates = JSON.parse(runCli(["list", "--search", APP, "--json"]).stdout);
  assert.equal(duplicates.count, 2);
  const original = duplicates.items.find(item => item.installLocation.toLowerCase() === INSTALL_DIR.toLowerCase());
  assert.ok(original);
  const sameName = JSON.parse(runCli(["uninstall", "--target", APP, "--apply", "--allow-real", "--json"], 3).stdout);
  assert.equal(sameName.ok, false);
  assert.equal(new Set(sameName.candidates.map(c => c.id)).size, 2);
  for (const edition of [INSTALL_DIR, second]) assert.ok(!fs.existsSync(path.join(edition, "cancel-observed")));
  assert.ok(regExists(UNINST_REG) && regExists(DUPLICATE_REG));
  console.log("      Scenario 7 PASSED (same name refused, neither installer launched)");

  console.log("\n========== SCENARIO 8 (EXIT ZERO WITHOUT REMOVAL) ==========");
  const cancelled = JSON.parse(runCli(["uninstall", "--id", original.id, "--target", APP, "--apply", "--allow-real", "--silent", "--json"], 1).stdout);
  assert.equal(cancelled.ok, false);
  assert.equal(cancelled.result.exitCode, 0);
  assert.match(cancelled.error, /仍处于已安装状态/);
  assert.equal(fs.readFileSync(path.join(INSTALL_DIR, "cancel-observed"), "utf8"), "cancelled");
  assert.ok(!fs.existsSync(path.join(second, "cancel-observed")));
  assert.ok(regExists(UNINST_REG) && regExists(DUPLICATE_REG));
  assert.ok(fs.existsSync(RESIDUE_FILE) && fs.existsSync(path.join(INSTALL_DIR, "app.txt")));
  const events = fs.readFileSync(path.join(AUDIT_DIR, "audit.jsonl"), "utf8").trim().split(/\r?\n/).map(l => JSON.parse(l));
  assert.ok(events.some(e => e.action === "uninstallVerification" && e.data.ok === false && e.data.failed === 1));
  console.log("      Scenario 8 PASSED (only selected ID launched, false success detected)");

  console.log("\n========== SCENARIO 9 (STALE SELECTION AND CORRUPTED BACKUP) ==========");
  cleanupAll();
  fs.mkdirSync(CONFLICT_DIR);
  fs.writeFileSync(conflictFile, "before");
  const stale = JSON.parse(runCli(["clean", "--target", CONFLICT, "--select", CONFLICT_DIR, "--select", path.join(CONFLICT_DIR, "not-a-candidate"), "--allow-real", "--apply", "--json"], 3).stdout);
  assert.equal(stale.ok, false);
  assert.equal(fs.readFileSync(conflictFile, "utf8"), "before");
  const moved = JSON.parse(runCli(["clean", "--target", CONFLICT, "--select", CONFLICT_DIR, "--allow-real", "--apply", "--json"]).stdout);
  const record = JSON.parse(fs.readFileSync(moved.manifestPath, "utf8"));
  assert.equal(record.format, 3);
  assert.equal(record.items.length, 1);
  const saved = path.join(record.items[0].savedPath, "settings.json");
  assert.ok(fs.realpathSync.native(saved).toLowerCase().startsWith(E2E_ENV.OU_TRASH_ROOT.toLowerCase() + path.sep));
  fs.writeFileSync(saved, "broken");
  for (const flags of [[], ["--apply"]]) {
    const result = JSON.parse(runCli(["restore", "--in", moved.manifestPath, ...flags, "--allow-real", "--json"], 1).stdout);
    assert.equal(result.ok, false);
    assert.equal(result.restored, 0);
    assert.ok(!fs.existsSync(CONFLICT_DIR));
    assert.equal(fs.readFileSync(saved, "utf8"), "broken");
  }
  fs.writeFileSync(saved, "before");
  assert.equal(JSON.parse(runCli(["restore", "--in", moved.manifestPath, "--apply", "--allow-real", "--json"]).stdout).ok, true);
  assert.equal(fs.readFileSync(conflictFile, "utf8"), "before");
  console.log("      Scenario 9 PASSED (no partial clean, invalid backup retained, valid retry restored)");

  console.log("\n========== SCENARIO 10 (ARP GONE, NSIS PAYLOAD STILL INSTALLED) ==========");
  cleanupAll();
  execFileSync(SETUP_EXE, ["/S"], { stdio: "inherit", windowsHide: true });
  fs.writeFileSync(path.join(INSTALL_DIR, "simulate-retained"), "on");
  const retained = JSON.parse(runCli(["uninstall", "--target", APP, "--apply", "--allow-real", "--silent", "--json"], 1).stdout);
  assert.equal(retained.ok, false);
  assert.equal(retained.result.exitCode, 0);
  assert.ok(!regExists(UNINST_REG));
  assert.ok(fs.existsSync(path.join(INSTALL_DIR, "Uninstall.exe")));
  assert.equal(fs.readFileSync(path.join(INSTALL_DIR, "app.txt"), "utf8"), "OpenUninstall V2 E2E Fixture Payload");
  assert.ok(regExists(RESIDUE_REG) && fs.existsSync(RESIDUE_FILE));
  assert.ok(fs.existsSync(retained.result.backupPath));
  console.log("      Scenario 10 PASSED (registration removal alone cannot confirm success)");
} finally {
  cleanupAll();
  if (fs.existsSync(SETUP_EXE)) fs.unlinkSync(SETUP_EXE);
}

console.log("\nALL 10 E2E SCENARIOS PASSED AND SANDBOX CLEANED!");
