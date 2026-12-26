import { JSDOM } from "jsdom";
import { StrictMode } from "react";
import type { AppItem } from "../src/types";

const dom = new JSDOM("<!doctype html><html><body></body></html>", {
  url: "https://test.invalid/",
  pretendToBeVisual: true,
});
const { window } = dom;
// jsdom doesn't implement native modal presentation. Keep React's cancel handler intact.
window.HTMLDialogElement.prototype.showModal = function () { this.open = true; };
window.HTMLDialogElement.prototype.close = function () { this.open = false; };
Object.assign(globalThis, {
  window, document: window.document, localStorage: window.localStorage,
  Node: window.Node, HTMLElement: window.HTMLElement,
  MutationObserver: window.MutationObserver,
});
// jsdom does not lay out elements. Give the real TanStack virtualizer a viewport.
const viewport = { width: 720, height: 480 };
Object.defineProperties(window.HTMLElement.prototype, {
  clientHeight: { get: () => viewport.height }, clientWidth: { get: () => viewport.width },
});
const { render, screen, within, cleanup, act, fireEvent } = await import("@testing-library/react");
const { default: App } = await import("../src/App");

function plan(id: string, mode: string) {
  return {
    command: `backend-${mode}-${id}`, modeLabel: `mode-${mode}`, willBackupReg: false,
    needsAdminHint: false, allowed: true, reason: "", token: `token-${mode}-${id}`,
  };
}
function app(id: string, sizeKb: number, extra: Partial<AppItem> = {}): AppItem {
  return {
    name: id, id, sizeKb, publisher: "Acme", version: "", installDate: "", source: "Win32",
    uninstallerKind: "NSIS", architecture: "64位", installLocation: "", registryPath: "",
    uninstallString: "unused-raw", quietUninstallString: "unused-quiet", quietPossible: true,
    uninstallPossible: true, scope: "user", isValid: true, isProtected: false, iconUrl: "",
    hasStartups: false, isOrphaned: false, certPublisher: "", certValid: null,
    standardPlan: plan(id, "standard"), silentPlan: plan(id, "silent"), ...extra,
  };
}
const apps = [app("Alpha", 5000), app("Driver", 4000, { riskLevel: "critical" }),
  app("Beta", 3000, { source: "Store" }), app("Gamma", 2000)];
const junk = (id: string, kind = "file", extra = {}) => ({
  id, kind, path: `mock/${id}`, sizeKb: 120, defaultChecked: true, safetyAllowed: true,
  confidence: "good", confidenceLabel: "良好", kindLabel: kind, ...extra,
});
const recovery = { id: "r1", kind: "batch", targetName: "Example", filePath: "mock/manifest.json", itemCount: 2 };
const calls: { method: string, params: any }[] = [];
let handlers: Record<string, (params: any) => unknown>;
let receive: (event: any) => void;
// RPC never leaves memory. Exercise the production bridge, including serialized responses.
window.chrome = { webview: {
  addEventListener(_type: string, fn: typeof receive) { receive = fn; },
  postMessage({ id, method, params }) {
    calls.push({ method, params });
    Promise.resolve().then(() => handlers[method](params)).then(
      (data) => receive({ data: JSON.stringify({ type: "response", id, ok: true, data }) }),
      (err) => receive({ data: { type: "response", id, ok: false, error: err.message } })
    );
  },
} };
const requests = (method: string) => calls.filter(c => c.method === method).map(c => c.params);
function resetHost() {
  calls.length = 0;
  window.history.replaceState(null, "", "/");
  localStorage.clear();
  handlers = {
    "apps.list": () => apps, "apps.getCert": () => null, "system.status": () => ({ isElevated: false }),
    "system.setThemeMode": () => null, "recovery.list": () => [recovery],
    "recovery.restore": ({ apply }) => ({ dryRun: !apply, ok: true, restored: 2, failed: 0, details: [], summary: "可处理两项" }),
    "junk.scanByApps": () => [junk("folder"), junk("key", "regKey")],
    "junk.clean": ({ junkIds }) => ({
      ok: true, deleted: junkIds.length, failed: 0, blocked: 0, errors: [], cleanedIds: junkIds,
      manifestPath: "mock/manifest.json", freedKb: 120,
    }),
    "apps.uninstallBatch": ({ appIds }) => ({
      ok: true, results: appIds.map((appId: string) => ({ appId, appName: appId, ok: true })), detectedJunk: [],
    }),
  };
}

async function mount(url = "/") {
  window.history.replaceState(null, "", url);
  await act(async () => { render(<StrictMode><App /></StrictMode>); });
}

export {
  act, cleanup, fireEvent, screen, within, mount, resetHost, handlers, requests, calls,
  app, apps, junk, plan, recovery, viewport,
};
