import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type {
  AppItem,
  AppSettings,
  JunkItem,
  ProgressEvent,
  RecoveryItem,
  SystemStatus,
  ThemeId,
  ViewId,
} from "./types";
import { getThemeMeta, THEMES } from "./lib/themes";
import { bridge } from "./lib/bridge";
import { TitleBar } from "./components/TitleBar";
import { Sidebar } from "./components/Sidebar";
import { AppsView } from "./components/AppsView";
import { InspectorDrawer } from "./components/InspectorDrawer";
import { JunkView } from "./components/JunkView";
import { RecoveryView } from "./components/RecoveryView";
import { SettingsView } from "./components/SettingsView";
import { UninstallModal } from "./components/UninstallModal";

const SETTINGS_KEY = "openuninstall.v2.settings";

function loadInitialSettings(): AppSettings {
  const params = new URLSearchParams(window.location.search);
  const urlTheme = params.get("theme") as ThemeId | null;
  let stored: Partial<AppSettings> = {};
  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (raw) stored = JSON.parse(raw);
  } catch {
    // ignore
  }
  const validTheme = (t: string | null | undefined): t is ThemeId =>
    Boolean(t && THEMES.some((item) => item.id === t));

  return {
    theme: validTheme(urlTheme) ? urlTheme : validTheme(stored.theme) ? stored.theme : "slate",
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
  const initialSelectAppliedRef = useRef(false);

  const [junkItems, setJunkItems] = useState<JunkItem[]>([]);
  const [scanningJunk, setScanningJunk] = useState(false);
  const [junkTargetLabel, setJunkTargetLabel] = useState("");

  const [recoveryItems, setRecoveryItems] = useState<RecoveryItem[]>([]);
  const [loadingRecovery, setLoadingRecovery] = useState(false);

  const [progress, setProgress] = useState<ProgressEvent | null>(null);
  const [uninstallModal, setUninstallModal] = useState<{ apps: AppItem[]; silent: boolean } | null>(null);
  const [toast, setToast] = useState<string | null>(null);
  const searchInputRef = useRef<HTMLInputElement>(null);

  const showToast = useCallback((msg: string) => {
    setToast(msg);
  }, []);

  useEffect(() => {
    if (!toast) return;
    const t = setTimeout(() => setToast(null), 3200);
    return () => clearTimeout(t);
  }, [toast]);

  // Apply theme to document & sync native Windows 11 DWM frame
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

  // Global keyboard shortcut Ctrl+F
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "f") {
        e.preventDefault();
        setActiveView("apps");
        searchInputRef.current?.focus();
        searchInputRef.current?.select();
      } else if (e.key === "Escape") {
        if (uninstallModal) return;
        if (query) setQuery("");
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [query, uninstallModal]);

  // Native event subscriptions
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
      setLoadingApps(true);
      try {
        const list = await bridge.listApps({ forceRefresh, includeSystem, scanDrives });
        setApps(list ?? []);
        // Support optional QA query param ?select=2 to inspect focused drawer + batch dock
        if (!initialSelectAppliedRef.current && list && list.length > 0) {
          initialSelectAppliedRef.current = true;
          const selectParam = new URLSearchParams(window.location.search).get("select");
          if (selectParam) {
            const sorted = [...list].sort((a, b) => b.sizeKb - a.sizeKb);
            const n = Math.min(sorted.length, Math.max(1, parseInt(selectParam, 10) || 1));
            setFocusedId(sorted[0].id);
            if (n > 1) {
              setSelectedIds(new Set(sorted.slice(0, n).map((x) => x.id)));
            }
          }
        }
      } catch (err) {
        showToast("加载已安装程序失败：" + (err instanceof Error ? err.message : String(err)));
      } finally {
        setLoadingApps(false);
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

  // Initial load
  useEffect(() => {
    bridge.getSystemStatus().then(setStatus).catch(() => {});
    fetchApps(false, settings.includeSystem, settings.scanDrives);
    fetchRecovery();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const updateSettings = (patch: Partial<AppSettings>) => {
    setSettings((prev) => {
      const next = { ...prev, ...patch };
      if (patch.includeSystem !== undefined || patch.scanDrives !== undefined) {
        fetchApps(false, next.includeSystem, next.scanDrives);
      }
      return next;
    });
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
    setActiveView("junk");
    setScanningJunk(true);
    setJunkItems([]);
    setJunkTargetLabel(
      targetApps.length === 1 ? targetApps[0].name : `${targetApps[0].name} 等 ${targetApps.length} 个程序`
    );
    try {
      const found = await bridge.scanJunkByApps(targetApps.map((a) => a.id));
      setJunkItems(found ?? []);
    } catch (err) {
      showToast("残留扫描失败：" + (err instanceof Error ? err.message : String(err)));
    } finally {
      setScanningJunk(false);
    }
  };

  const handleScanJunkByName = async (name: string, publisher: string) => {
    setScanningJunk(true);
    setJunkItems([]);
    setJunkTargetLabel(name);
    try {
      const found = await bridge.scanJunkByName(name, publisher);
      setJunkItems(found ?? []);
    } catch (err) {
      showToast("残留扫描失败：" + (err instanceof Error ? err.message : String(err)));
    } finally {
      setScanningJunk(false);
    }
  };

  const totalSizeKb = useMemo(
    () => apps.reduce((acc, a) => acc + Math.max(0, a.sizeKb), 0),
    [apps]
  );

  const matchCount = useMemo(() => {
    const q = query.trim().toLowerCase();
    if (!q) return apps.length;
    return apps.filter(
      (a) =>
        a.name.toLowerCase().includes(q) ||
        a.publisher.toLowerCase().includes(q) ||
        a.installLocation.toLowerCase().includes(q)
    ).length;
  }, [apps, query]);

  const focusedApp = useMemo(
    () => apps.find((a) => a.id === focusedId) ?? null,
    [apps, focusedId]
  );

  return (
    <div
      className="h-screen w-screen flex flex-col overflow-hidden"
      style={{ backgroundColor: "var(--bg-canvas)", color: "var(--text-primary)" }}
    >
      <TitleBar
        query={query}
        onQueryChange={(val) => {
          setQuery(val);
          if (val && activeView !== "apps") setActiveView("apps");
        }}
        matchCount={matchCount}
        totalCount={apps.length}
        theme={settings.theme}
        onThemeChange={(t) => updateSettings({ theme: t })}
        status={status}
        maximized={maximized}
        searchInputRef={searchInputRef}
      />

      <div className="flex-1 flex min-h-0 overflow-hidden">
        <Sidebar
          activeView={activeView}
          onSelectView={(v) => {
            setActiveView(v);
            if (v === "recovery") fetchRecovery();
          }}
          appCount={apps.length}
          totalSizeKb={totalSizeKb}
          junkCount={junkItems.length}
          recoveryCount={recoveryItems.length}
          loadingApps={loadingApps}
        />

        <main className="flex-1 flex min-w-0 min-h-0 overflow-hidden">
          {activeView === "apps" && (
            <>
              <AppsView
                apps={apps}
                loading={loadingApps}
                progress={progress?.channel === "scanApps" ? progress : null}
                query={query}
                selectedIds={selectedIds}
                focusedId={focusedId}
                includeSystem={settings.includeSystem}
                onToggleIncludeSystem={(v) => updateSettings({ includeSystem: v })}
                onFocusApp={setFocusedId}
                onToggleSelect={handleToggleSelect}
                onSetSelectedIds={setSelectedIds}
                onRefresh={() => fetchApps(true)}
                onRequestUninstall={(targetApps, silent) =>
                  setUninstallModal({ apps: targetApps, silent })
                }
                onRequestScanJunk={handleScanJunkByApps}
              />
              {focusedApp && (
                <InspectorDrawer
                  app={focusedApp}
                  onClose={() => setFocusedId(null)}
                  onUninstall={(a, silent) => setUninstallModal({ apps: [a], silent })}
                  onScanJunk={(a) => handleScanJunkByApps([a])}
                  onToast={showToast}
                />
              )}
            </>
          )}

          {activeView === "junk" && (
            <JunkView
              items={junkItems}
              scanning={scanningJunk}
              progress={progress?.channel === "scanJunk" ? progress : null}
              targetLabel={junkTargetLabel}
              onScanByName={handleScanJunkByName}
              onCleaned={() => fetchRecovery()}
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
      </div>

      {/* Uninstall & Auto-Junk Modal */}
      {uninstallModal && (
        <UninstallModal
          apps={uninstallModal.apps}
          initialSilent={uninstallModal.silent && settings.defaultSilent}
          defaultAutoScanJunk={settings.autoScanJunk}
          liveProgress={progress}
          onClose={() => setUninstallModal(null)}
          onCompleted={() => {
            setSelectedIds(new Set());
            fetchApps(true);
            fetchRecovery();
          }}
          onToast={showToast}
        />
      )}

      {/* Subtle Bottom-Right Toast */}
      {toast && (
        <div
          className="fixed bottom-5 right-5 z-50 px-4 py-2.5 rounded-xl border text-[12.5px] font-medium animate-modal"
          style={{
            backgroundColor: "var(--bg-elevated)",
            borderColor: "var(--accent-border)",
            color: "var(--text-primary)",
            boxShadow: "var(--shadow-float)",
          }}
        >
          {toast}
        </div>
      )}
    </div>
  );
}
