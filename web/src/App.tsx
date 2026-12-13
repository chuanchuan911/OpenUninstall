import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type {
  AppItem,
  AppSettings,
  JunkItem,
  ProgressEvent,
  RecoveryItem,
  SystemStatus,
  ViewId,
} from "./types";
import { getThemeMeta, normalizeThemeId } from "./lib/themes";
import { bridge } from "./lib/bridge";
import { TopBar } from "./components/TopBar";
import { AppsView } from "./components/AppsView";
import { DetailStage } from "./components/DetailStage";
import { JunkView } from "./components/JunkView";
import { RecoveryView } from "./components/RecoveryView";
import { SettingsView } from "./components/SettingsView";
import { UninstallModal } from "./components/UninstallModal";

const SETTINGS_KEY = "openuninstall.v2.settings.v2";

function loadInitialSettings(): AppSettings {
  const params = new URLSearchParams(window.location.search);
  const urlTheme = normalizeThemeId(params.get("theme"));
  let stored: Partial<AppSettings> = {};
  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (raw) stored = JSON.parse(raw);
  } catch {
    // ignore
  }
  const storedTheme = normalizeThemeId(stored.theme);

  return {
    theme: urlTheme ?? storedTheme ?? "obsidian",
    defaultSilent: stored.defaultSilent ?? true,
    autoScanJunk: stored.autoScanJunk ?? true,
    includeSystem: stored.includeSystem ?? false,
    scanDrives: stored.scanDrives ?? false,
  };
}

function loadInitialView(): ViewId {
  const v = new URLSearchParams(window.location.search).get("view");
  if (v === "apps" || v === "junk" || v === "recovery" || v === "settings") return v;
  return "apps";
}

export default function App() {
  const [settings, setSettings] = useState<AppSettings>(loadInitialSettings);
  const [activeView, setActiveView] = useState<ViewId>(loadInitialView);
  const [query, setQuery] = useState(() => new URLSearchParams(window.location.search).get("query") || "");
  const [status, setStatus] = useState<SystemStatus | null>(null);
  const [maximized, setMaximized] = useState(false);

  const [apps, setApps] = useState<AppItem[]>([]);
  const [loadingApps, setLoadingApps] = useState(true);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());
  const [focusedId, setFocusedId] = useState<string | null>(null);
  const lastClickedIdRef = useRef<string | null>(null);
  const initialFocusAppliedRef = useRef(false);
  const appsReqSeqRef = useRef(0);
  const junkReqSeqRef = useRef(0);

  const [junkItems, setJunkItems] = useState<JunkItem[]>([]);
  const [scanningJunk, setScanningJunk] = useState(false);
  const [junkTargetLabel, setJunkTargetLabel] = useState("");

  const [recoveryItems, setRecoveryItems] = useState<RecoveryItem[]>([]);
  const [loadingRecovery, setLoadingRecovery] = useState(false);

  const [progress, setProgress] = useState<ProgressEvent | null>(null);
  const [uninstallModal, setUninstallModal] = useState<{ apps: AppItem[]; silent: boolean } | null>(null);
  const [toast, setToast] = useState<string | null>(null);
  const searchInputRef = useRef<HTMLInputElement>(null);

  const showToast = useCallback((msg: string) => setToast(msg), []);

  useEffect(() => {
    if (!toast) return;
    const t = setTimeout(() => setToast(null), 2800);
    return () => clearTimeout(t);
  }, [toast]);

  // Apply theme & sync Win11 DWM frame
  useEffect(() => {
    document.documentElement.setAttribute("data-theme", settings.theme);
    const meta = getThemeMeta(settings.theme);
    bridge.setThemeMode(meta.isDark, meta.bgHex).catch(() => {});
    try {
      localStorage.setItem(SETTINGS_KEY, JSON.stringify(settings));
    } catch {
      // ignore
    }
  }, [settings]);

  // Global keyboard shortcuts
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "f") {
        e.preventDefault();
        setActiveView("apps");
        setTimeout(() => {
          searchInputRef.current?.focus();
          searchInputRef.current?.select();
        }, 0);
      } else if (e.key === "Escape" && !uninstallModal) {
        if (query) setQuery("");
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [query, uninstallModal]);

  useEffect(() => {
    const offProgress = bridge.onProgress((ev) => setProgress(ev));
    const offWin = bridge.onWindowState((st) => setMaximized(Boolean(st.maximized)));
    return () => {
      offProgress();
      offWin();
    };
  }, []);

  const fetchApps = useCallback(
    async (forceRefresh = false, includeSystem = settings.includeSystem, scanDrives = settings.scanDrives) => {
      const seq = ++appsReqSeqRef.current;
      setLoadingApps(true);
      try {
        const list = await bridge.listApps({ forceRefresh, includeSystem, scanDrives });
        if (seq !== appsReqSeqRef.current) return;
        const safeList = list ?? [];
        setApps(safeList);
        // 同步裁剪已失效的勾选与焦点 ID，防缓存陈旧错选
        const validIds = new Set(safeList.map((x) => x.id));
        setSelectedIds((prev) => {
          let changed = false;
          const next = new Set<string>();
          for (const id of prev) {
            if (validIds.has(id)) next.add(id);
            else changed = true;
          }
          return changed ? next : prev;
        });
        if (!initialFocusAppliedRef.current && safeList.length > 0) {
          initialFocusAppliedRef.current = true;
          const sorted = [...safeList].sort((a, b) => b.sizeKb - a.sizeKb);
          // Always auto-focus the largest app on launch so the right Detail Stage is rich & immediate
          setFocusedId(sorted[0].id);
          const selectParam = new URLSearchParams(window.location.search).get("select");
          if (selectParam) {
            const n = Math.min(sorted.length, Math.max(1, parseInt(selectParam, 10) || 1));
            if (n >= 2) {
              setSelectedIds(new Set(sorted.slice(0, n).map((x) => x.id)));
            }
          }
        } else {
          setFocusedId((prev) => {
            if (prev && validIds.has(prev)) return prev;
            if (safeList.length === 0) return null;
            const sorted = [...safeList].sort((a, b) => b.sizeKb - a.sizeKb);
            return sorted[0].id;
          });
        }
      } catch (err) {
        if (seq !== appsReqSeqRef.current) return;
        showToast("加载应用列表失败：" + (err instanceof Error ? err.message : String(err)));
      } finally {
        if (seq === appsReqSeqRef.current) setLoadingApps(false);
      }
    },
    [settings.includeSystem, settings.scanDrives, showToast]
  );

  const fetchRecovery = useCallback(async () => {
    setLoadingRecovery(true);
    try {
      const list = await bridge.listRecovery();
      setRecoveryItems(list ?? []);
    } catch {
      // ignore
    } finally {
      setLoadingRecovery(false);
    }
  }, []);

  useEffect(() => {
    bridge.getSystemStatus().then(setStatus).catch(() => {});
    fetchApps(false, settings.includeSystem, settings.scanDrives);
    fetchRecovery();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const updateSettings = (patch: Partial<AppSettings>) => {
    const next = { ...settings, ...patch };
    setSettings(next);
    if (patch.includeSystem !== undefined || patch.scanDrives !== undefined) {
      fetchApps(false, next.includeSystem, next.scanDrives);
    }
  };

  const handleToggleSelect = (id: string, shiftKey: boolean, orderedIds: string[]) => {
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (shiftKey && lastClickedIdRef.current) {
        const a = orderedIds.indexOf(lastClickedIdRef.current);
        const b = orderedIds.indexOf(id);
        if (a !== -1 && b !== -1) {
          const [start, end] = a < b ? [a, b] : [b, a];
          for (let i = start; i <= end; i++) next.add(orderedIds[i]);
          return next;
        }
      }
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
    lastClickedIdRef.current = id;
  };

  const handleScanJunkByApps = async (targetApps: AppItem[]) => {
    if (targetApps.length === 0) return;
    const seq = ++junkReqSeqRef.current;
    setActiveView("junk");
    setScanningJunk(true);
    setJunkItems([]);
    setJunkTargetLabel(
      targetApps.length === 1 ? targetApps[0].name : `${targetApps[0].name} 等 ${targetApps.length} 个应用`
    );
    try {
      const found = await bridge.scanJunkByApps(targetApps.map((a) => a.id));
      if (seq !== junkReqSeqRef.current) return;
      setJunkItems(found ?? []);
    } catch (err) {
      if (seq !== junkReqSeqRef.current) return;
      showToast("残留扫描失败：" + (err instanceof Error ? err.message : String(err)));
    } finally {
      if (seq === junkReqSeqRef.current) setScanningJunk(false);
    }
  };

  const handleScanJunkByName = async (name: string, publisher: string) => {
    const seq = ++junkReqSeqRef.current;
    setScanningJunk(true);
    setJunkItems([]);
    setJunkTargetLabel(name);
    try {
      const found = await bridge.scanJunkByName(name, publisher);
      if (seq !== junkReqSeqRef.current) return;
      setJunkItems(found ?? []);
    } catch (err) {
      if (seq !== junkReqSeqRef.current) return;
      showToast("残留扫描失败：" + (err instanceof Error ? err.message : String(err)));
    } finally {
      if (seq === junkReqSeqRef.current) setScanningJunk(false);
    }
  };

  const focusedApp = useMemo(
    () => apps.find((a) => a.id === focusedId) ?? null,
    [apps, focusedId]
  );

  const selectedApps = useMemo(
    () => apps.filter((a) => selectedIds.has(a.id)),
    [apps, selectedIds]
  );

  return (
    <div
      className="h-screen w-screen flex flex-col overflow-hidden"
      style={{ backgroundColor: "var(--bg-base)", color: "var(--ink-primary)" }}
    >
      <TopBar
        activeView={activeView}
        onSelectView={(v) => {
          setActiveView(v);
          if (v === "recovery") fetchRecovery();
        }}
        appCount={apps.length}
        junkCount={junkItems.length}
        recoveryCount={recoveryItems.length}
        loadingApps={loadingApps}
        theme={settings.theme}
        onThemeChange={(t) => updateSettings({ theme: t })}
        status={status}
        maximized={maximized}
      />

      <main className="flex-1 flex min-h-0 overflow-hidden">
        {activeView === "apps" && (
          <>
            <AppsView
              apps={apps}
              loading={loadingApps}
              progress={progress?.channel === "scanApps" ? progress : null}
              query={query}
              onQueryChange={setQuery}
              searchInputRef={searchInputRef}
              selectedIds={selectedIds}
              focusedId={focusedId}
              includeSystem={settings.includeSystem}
              onToggleIncludeSystem={(v) => updateSettings({ includeSystem: v })}
              onFocusApp={setFocusedId}
              onToggleSelect={handleToggleSelect}
              onSetSelectedIds={setSelectedIds}
              onRefresh={() => fetchApps(true)}
            />
            <DetailStage
              focusedApp={focusedApp}
              selectedApps={selectedApps}
              defaultSilent={settings.defaultSilent}
              defaultAutoJunk={settings.autoScanJunk}
              onRemoveFromSelection={(id) =>
                setSelectedIds((prev) => {
                  const next = new Set(prev);
                  next.delete(id);
                  return next;
                })
              }
              onClearSelection={() => setSelectedIds(new Set())}
              onUninstall={(targetApps, silent) =>
                setUninstallModal({ apps: targetApps, silent })
              }
              onScanJunk={handleScanJunkByApps}
              onToast={showToast}
            />
          </>
        )}

        {activeView === "junk" && (
          <JunkView
            items={junkItems}
            scanning={scanningJunk}
            progress={progress?.channel === "scanJunk" ? progress : null}
            targetLabel={junkTargetLabel}
            onScanByName={handleScanJunkByName}
            onCleaned={(res, submittedIds) => {
              const removedList = res.cleanedIds ?? (res.ok ? submittedIds : []);
              if (removedList.length > 0) {
                const removed = new Set(removedList);
                setJunkItems((prev) => prev.filter((item) => !removed.has(item.id)));
              }
              fetchRecovery();
            }}
            onGoToRecovery={() => {
              fetchRecovery();
              setActiveView("recovery");
            }}
            onToast={showToast}
          />
        )}

        {activeView === "recovery" && (
          <RecoveryView
            items={recoveryItems}
            loading={loadingRecovery}
            status={status}
            onRefresh={fetchRecovery}
            onRestored={() => {
              fetchRecovery();
              fetchApps(true);
            }}
            onToast={showToast}
          />
        )}

        {activeView === "settings" && (
          <SettingsView
            settings={settings}
            status={status}
            onUpdateSettings={updateSettings}
            onSelectTheme={(t) => updateSettings({ theme: t })}
          />
        )}
      </main>

      {uninstallModal && (
        <UninstallModal
          apps={uninstallModal.apps}
          initialSilent={uninstallModal.silent}
          defaultAutoScanJunk={settings.autoScanJunk}
          liveProgress={progress}
          onClose={() => setUninstallModal(null)}
          onCompleted={() => {
            setSelectedIds(new Set());
            fetchApps(false);
            fetchRecovery();
          }}
          onToast={showToast}
        />
      )}

      {toast && (
        <div
          className="fixed bottom-5 right-6 z-50 px-4 py-2 rounded-full text-[12.5px] font-medium animate-in"
          style={{
            backgroundColor: "var(--accent)",
            color: "var(--accent-fg)",
            boxShadow: "var(--shadow-popover)",
          }}
        >
          {toast}
        </div>
      )}
    </div>
  );
}
