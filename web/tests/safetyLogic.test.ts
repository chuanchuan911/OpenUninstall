import assert from "node:assert/strict";
import test from "node:test";
import type { AppItem, JunkItem } from "../src/types";
import {
  computeBulkSelectableIds,
  computeRangeSelection,
  countHiddenSelected,
  isCriticalApp,
  reconcileJunkSelection,
  resolveEffectiveUninstallCommand,
  toggleVisibleSafeSelection,
} from "../src/lib/safetyLogic";

function makeApp(overrides: Partial<AppItem> & { id: string; name: string }): AppItem {
  return {
    publisher: "Acme",
    version: "1.0",
    installDate: "2026-01-01",
    sizeKb: 1024,
    source: "Win32",
    uninstallerKind: "NSIS",
    architecture: "64位",
    scope: "machine",
    installLocation: `C:\\Program Files\\${overrides.name}`,
    registryPath: `HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\${overrides.id}`,
    uninstallString: `"C:\\Program Files\\${overrides.name}\\uninstall.exe"`,
    quietUninstallString: `"C:\\Program Files\\${overrides.name}\\uninstall.exe" /S`,
    quietPossible: true,
    uninstallPossible: true,
    isProtected: false,
    isOrphaned: false,
    hasStartups: false,
    isValid: true,
    riskLevel: "normal",
    riskReason: "",
    certPublisher: "",
    certValid: null,
    iconUrl: "",
    ...overrides,
  };
}

function makeJunk(overrides: Partial<JunkItem> & { id: string }): JunkItem {
  return {
    appId: "app1",
    appName: "Demo",
    kind: "dir",
    kindLabel: "目录",
    path: `C:\\Users\\Demo\\AppData\\Local\\${overrides.id}`,
    valueName: "",
    detail: "残留",
    sizeKb: 10,
    confidence: "veryGood",
    confidenceLabel: "极高置信",
    confidenceScore: 10,
    reasons: [],
    safetyAllowed: true,
    safetyReason: "allow-real",
    defaultChecked: true,
    ...overrides,
  };
}

test("toggleVisibleSafeSelection excludes critical drivers and protected components", () => {
  const normal1 = makeApp({ id: "a1", name: "App One" });
  const driver = makeApp({ id: "drv", name: "NVIDIA Graphics Driver", riskLevel: "critical" });
  const sysComp = makeApp({ id: "sys", name: "System Component", isProtected: true });
  const normal2 = makeApp({ id: "a2", name: "App Two" });
  const list = [normal1, driver, sysComp, normal2];

  assert.equal(isCriticalApp(driver), true);
  assert.equal(isCriticalApp(sysComp), true);
  assert.deepEqual(computeBulkSelectableIds(list), ["a1", "a2"]);

  const selected = toggleVisibleSafeSelection(new Set(), list);
  assert.deepEqual([...selected].sort(), ["a1", "a2"]);
  assert.equal(selected.has("drv"), false);
  assert.equal(selected.has("sys"), false);

  // Toggling again deselects only visible safe items
  const toggledOff = toggleVisibleSafeSelection(selected, list);
  assert.equal(toggledOff.size, 0);
});

test("computeRangeSelection skips critical apps inside Shift range and handles stale anchors", () => {
  const a1 = makeApp({ id: "a1", name: "Alpha" });
  const drv = makeApp({ id: "drv", name: "Intel Chipset Driver", riskLevel: "critical" });
  const a2 = makeApp({ id: "a2", name: "Beta" });
  const a3 = makeApp({ id: "a3", name: "Gamma" });
  const orderedIds = ["a1", "drv", "a2", "a3"];
  const map = new Map([a1, drv, a2, a3].map((a) => [a.id, a]));

  // Shift-select from a1 -> a3 skips drv automatically
  const ranged = computeRangeSelection(new Set(["a1"]), orderedIds, "a1", "a3", true, map);
  assert.deepEqual([...ranged].sort(), ["a1", "a2", "a3"]);
  assert.equal(ranged.has("drv"), false);

  // Stale anchor from another filter falls back to single toggle
  const fallback = computeRangeSelection(new Set(["hidden_prev"]), orderedIds, "hidden_prev", "a2", true, map);
  assert.deepEqual([...fallback].sort(), ["a2", "hidden_prev"]);
});

test("countHiddenSelected detects selected apps hidden by active search/filter", () => {
  const a1 = makeApp({ id: "a1", name: "Alpha" });
  const a2 = makeApp({ id: "a2", name: "Beta" });
  assert.equal(countHiddenSelected(new Set(["a1", "a2", "a3"]), [a1]), 2);
  assert.equal(countHiddenSelected(new Set(["a1"]), [a1, a2]), 0);
});

test("resolveEffectiveUninstallCommand forces interactive for critical & Steam and shows safe trash for SimpleDelete", () => {
  const driver = makeApp({ id: "d1", name: "Realtek Driver", riskLevel: "critical" });
  const driverPreview = resolveEffectiveUninstallCommand(driver, true, false);
  assert.equal(driverPreview.command, driver.uninstallString);
  assert.match(driverPreview.modeLabel, /强制禁用静默/);
  assert.equal(driverPreview.needsAdminHint, true);

  const steam = makeApp({
    id: "s1",
    name: "CS2",
    source: "Steam",
    uninstallerKind: "Steam",
    quietPossible: false,
    uninstallString: '"D:\\Steam\\steam.exe" steam://uninstall/730',
  });
  const steamPreview = resolveEffectiveUninstallCommand(steam, true, false);
  assert.equal(steamPreview.modeLabel, "Steam 官方交互");
  assert.equal(steamPreview.needsAdminHint, false);

  const portable = makeApp({
    id: "p1",
    name: "PortableTool",
    uninstallerKind: "便携/直接删除",
    installLocation: "D:\\Tools\\PortableTool",
    registryPath: "",
  });
  const portablePreview = resolveEffectiveUninstallCommand(portable, true, true);
  assert.match(portablePreview.command, /可回滚批次回收站/);
  assert.equal(portablePreview.willBackupReg, false);
  assert.equal(portablePreview.needsAdminHint, false);
});

test("reconcileJunkSelection preserves manual unchecks after partial cleanup and resets on brand new scan", () => {
  const j1 = makeJunk({ id: "j1" });
  const j2 = makeJunk({ id: "j2" });
  const j3 = makeJunk({ id: "j3", safetyAllowed: false, defaultChecked: true });

  // Brand-new scan selects only safetyAllowed && defaultChecked
  const init = reconcileJunkSelection(new Set(), new Set(), [j1, j2, j3]);
  assert.deepEqual([...init.nextSelected].sort(), ["j1", "j2"]);

  // User manually unchecks j2, then cleans j1 -> j2 must NOT get re-checked!
  const afterPartial = reconcileJunkSelection(new Set(["j1"]), init.nextKnownIds, [j2, j3]);
  assert.deepEqual([...afterPartial.nextSelected], []);

  // New scan with brand-new ID j4 resets to safe defaults
  const j4 = makeJunk({ id: "j4" });
  const afterRescan = reconcileJunkSelection(afterPartial.nextSelected, afterPartial.nextKnownIds, [j4]);
  assert.deepEqual([...afterRescan.nextSelected], ["j4"]);
});
