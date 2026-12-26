import type {
  AppItem,
  CleanJunkResult,
  JunkItem,
  ProgressEvent,
  RecoveryItem,
  RestoreResult,
  SystemStatus,
  UninstallBatchResult,
} from "../types";

declare global {
  interface Window {
    chrome?: {
      webview?: {
        postMessage(message: unknown): void;
        addEventListener(type: "message", listener: (ev: { data: unknown }) => void): void;
        removeEventListener(type: "message", listener: (ev: { data: unknown }) => void): void;
      };
    };
  }
}

type PendingCall = {
  resolve: (value: unknown) => void;
  reject: (reason?: unknown) => void;
};

type EventHandler = (data: unknown) => void;

class NativeBridge {
  private seq = 1;
  private pending = new Map<string, PendingCall>();
  private listeners = new Map<string, Set<EventHandler>>();
  private initialized = false;

  public get isNative(): boolean {
    return typeof window !== "undefined" && Boolean(window.chrome?.webview);
  }

  private ensureInit() {
    if (this.initialized || !this.isNative) return;
    this.initialized = true;
    window.chrome!.webview!.addEventListener("message", (ev) => {
      let msg: unknown;
      try {
        msg = typeof ev.data === "string" ? JSON.parse(ev.data) : ev.data;
      } catch {
        return;
      }
      if (!msg || typeof msg !== "object") return;
      const rec = msg as Record<string, unknown>;
      if (rec.type === "response" && typeof rec.id === "string") {
        const p = this.pending.get(rec.id);
        if (!p) return;
        this.pending.delete(rec.id);
        if (rec.ok) p.resolve(rec.data);
        else p.reject(new Error(String(rec.error || "调用失败")));
      } else if (rec.type === "event" && typeof rec.event === "string") {
        const set = this.listeners.get(rec.event);
        if (set) {
          for (const fn of set) {
            try {
              fn(rec.data);
            } catch {
              // ignore handler errors
            }
          }
        }
      }
    });
  }

  public on<T = unknown>(eventName: string, handler: (data: T) => void): () => void {
    this.ensureInit();
    let set = this.listeners.get(eventName);
    if (!set) {
      set = new Set();
      this.listeners.set(eventName, set);
    }
    const wrapped = handler as EventHandler;
    set.add(wrapped);
    return () => {
      set?.delete(wrapped);
    };
  }

  public call<T = unknown>(method: string, params?: Record<string, unknown>): Promise<T> {
    this.ensureInit();
    if (!this.isNative) {
      return Promise.resolve(this.browserFallback(method) as T);
    }
    const id = `rpc_${this.seq++}_${Date.now()}`;
    return new Promise<T>((resolve, reject) => {
      this.pending.set(id, {
        resolve: resolve as (value: unknown) => void,
        reject,
      });
      try {
        window.chrome!.webview!.postMessage({ id, method, params: params ?? {} });
      } catch (err) {
        this.pending.delete(id);
        reject(err);
      }
    });
  }

  private browserFallback(method: string): unknown {
    if (method === "system.status") {
      return {
        isElevated: false,
        appVersion: "2.0.0",
        bcuEngineVersion: "6.3 (Apache-2.0)",
        osVersion: "Windows 11 Preview",
        sandboxDir: "C:\\Users\\Dev\\AppData\\Local\\OpenUninstall\\sandbox",
        trashDir: "C:\\Users\\Dev\\AppData\\Local\\OpenUninstall\\trash",
        backupDir: "C:\\Users\\Dev\\AppData\\Local\\OpenUninstall\\backups",
        logsDir: "C:\\Users\\Dev\\AppData\\Local\\OpenUninstall\\logs",
      } satisfies SystemStatus;
    }
    if (method === "apps.list" || method === "recovery.list" || method.startsWith("junk.scan")) {
      return [];
    }
    return null;
  }

  // Typed API helpers
  windowMinimize = () => this.call("window.minimize");
  windowToggleMaximize = () => this.call<{ maximized: boolean }>("window.toggleMaximize");
  windowClose = () => this.call("window.close");
  windowStartDrag = () => this.call("window.startDrag");

  getSystemStatus = () => this.call<SystemStatus>("system.status");
  setThemeMode = (isDark: boolean, bgHex: string) =>
    this.call("system.setThemeMode", { isDark, bgHex });
  revealPath = (path: string) => this.call("system.revealPath", { path });
  openFolder = (path: string) => this.call("system.openFolder", { path });
  copyText = async (text: string) => {
    if (this.isNative) {
      await this.call("system.copyText", { text });
    } else if (navigator.clipboard) {
      await navigator.clipboard.writeText(text);
    }
  };
  relaunchAdmin = () => this.call("system.relaunchAdmin");

  listApps = (opts?: { forceRefresh?: boolean; includeSystem?: boolean; scanDrives?: boolean }) =>
    this.call<AppItem[]>("apps.list", opts ?? {});

  getAppCert = (appId: string) =>
    this.call<{ certPublisher: string; certValid: boolean | null }>("apps.getCert", { appId });

  uninstallBatch = (appIds: string[], silent: boolean, autoScanJunk: boolean, allowCritical = false) =>
    this.call<UninstallBatchResult>("apps.uninstallBatch", { appIds, silent, autoScanJunk, allowCritical });

  cancelUninstall = () => this.call("apps.cancelUninstall");

  scanJunkByApps = (appIds: string[]) => this.call<JunkItem[]>("junk.scanByApps", { appIds });

  scanJunkByName = (name: string, publisher = "", installLocation = "") =>
    this.call<JunkItem[]>("junk.scanByName", { name, publisher, installLocation });

  cleanJunk = (junkIds: string[], targetName: string) =>
    this.call<CleanJunkResult>("junk.clean", { junkIds, targetName });

  listRecovery = () => this.call<RecoveryItem[]>("recovery.list");

  restoreRecovery = (filePath: string, kind: string, apply: boolean) =>
    this.call<RestoreResult>("recovery.restore", { filePath, kind, apply });

  onProgress = (handler: (ev: ProgressEvent) => void) => this.on<ProgressEvent>("progress", handler);
  onWindowState = (handler: (ev: { maximized: boolean }) => void) =>
    this.on<{ maximized: boolean }>("windowState", handler);
}

export const bridge = new NativeBridge();
