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
import {
  computeBulkSelectableIds,
  computeRangeSelection,
  countHiddenSelected,
  isCriticalApp,
  isOculus,
  reconcileJunkSelection,
} from "./lib/safetyLogic";
import { TopBar } from "./components/TopBar";
import { AppsView, useAppList } from "./components/AppsView";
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
    if (raw) stored = JSON.parse(raw) ?? {};
  } catch {
    // ignore
  }
  const storedTheme = normalizeThemeId(stored.theme);

  return {
    theme: urlTheme ?? storedTheme ?? "obsidian",
    defaultSilent: typeof stored.defaultSilent === "boolean" ? stored.defaultSilent : true,
    autoScanJunk: typeof stored.autoScanJunk === "boolean" ? stored.autoScanJunk : true,
    includeSystem: typeof stored.includeSystem === "boolean" ? stored.includeSystem : false,
    scanDrives: typeof stored.scanDrives === "boolean" ? stored.scanDrives : false,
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
  const appsById = useMemo(() => new Map(apps.map(a => [a.id, a])), [apps]);
  const [loadingApps, setLoadingApps] = useState(true);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());
  const [focusedId, setFocusedId] = useState<string | null>(null);
  const appList = useAppList(apps, query);
  const anchorRef = useRef<{ id: string; order: string[] } | null>(null);
  const startupSelection = useRef(new URLSearchParams(window.location.search).get("select"));
  const [busy, setBusy] = useState(false);
  const [appError, setAppError] = useState("");
  const recoveryReqSeqRef = useRef(0);
  const appsReqSeqRef = useRef(0);
  const junkReqSeqRef = useRef(0);

  const [junkItems, setJunkItems] = useState<JunkItem[]>([]);
  const [junkSelection, setJunkSelection] = useState<Set<string>>(new Set());
  const [junkError, setJunkError] = useState("");
  const [scanningJunk, setScanningJunk] = useState(false);
  const [junkTargetLabel, setJunkTargetLabel] = useState("");

  const [recoveryItems, setRecoveryItems] = useState<RecoveryItem[]>([]);
  const [recoveryError, setRecoveryError] = useState("");
  const [loadingRecovery, setLoadingRecovery] = useState(false);

  const [progress, setProgress] = useState<ProgressEvent | null>(null);
  const [uninstallModal, setUninstallModal] = useState<{ apps: AppItem[]; silent: boolean } | null>(null);
  const [toast, setToast] = useState<string | null>(null);
  const searchInputRef = useRef<HTMLInputElement>(null);

  const showToast = useCallback((msg: string) => setToast(msg), []);

  useEffect(() => {
    if (loadingApps || !startupSelection.current) return;
    const count = Number(startupSelection.current);
    startupSelection.current = null;
    if (Number.isSafeInteger(count) && count > 0) {
      setSelectedIds(new Set(computeBulkSelectableIds(appList.filtered).slice(0, count)));
    }
  }, [loadingApps, appList.filtered]);

  useEffect(() => {
    if (!toast) return;
    const t = setTimeout(() => setToast(null), 2800);
    return () => clearTimeout(t);
  }, [toast]);

  // Apply theme & sync Win11 DWM frame
  useEffect(() => {
    document.documentElement.setAttribute("data-theme", settings.theme);
    const meta = getThemeMeta(settings.theme);
    bridge.setThemeMode(meta.isDark, meta.bgHex).catch(() => showToast("同步窗口主题失败"));
  }, [settings.theme, showToast]);

  useEffect(() => {
    try {
      localStorage.setItem(SETTINGS_KEY, JSON.stringify(settings));
    } catch {
      showToast("无法保存设置，本次设置仅在当前窗口生效");
    }
  }, [settings, showToast]);

  // Global keyboard shortcuts
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.defaultPrevented || e.isComposing || busy || uninstallModal || document.querySelector("dialog[open]")) return;
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "f") {
        e.preventDefault();
        setActiveView("apps");
        setTimeout(() => {
          searchInputRef.current?.focus();
          searchInputRef.current?.select();
        }, 0);
      } else if (e.key === "Escape" && activeView === "apps") {
        if (query) setQuery("");
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [query, activeView, busy, uninstallModal]);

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
      setAppError("");
      setProgress(null);
      anchorRef.current = null;
      try {
        const list = await bridge.listApps({ forceRefresh, includeSystem, scanDrives });
        if (seq !== appsReqSeqRef.current) return;
        if (!Array.isArray(list)) throw new Error("宿主返回了无效的应用列表");
        const nextById = new Map<string, AppItem>();
        const ambiguous = new Set<string>();
        for (const app of list) {
          // Match HostPolicy.ReadIds so an invalid entry can't invalidate a whole batch.
          if (typeof app?.id !== "string" || !app.id || app.id.length > 256 ||
              app.id !== app.id.trim() || /\p{Cc}/u.test(app.id)) continue;
          if (nextById.has(app.id)) ambiguous.add(app.id);
          nextById.set(app.id, app);
        }
        for (const id of ambiguous) nextById.delete(id);
        if (nextById.size !== list.length) {
          setAppError(`应用标识缺失或重复，或格式无效，已跳过 ${list.length - nextById.size} 条记录，请重新扫描`);
        }
        setApps([...nextById.values()]);
        // Reusing an ID must not silently transfer an old check to a changed plan.
        setSelectedIds(prev => new Set([...prev].filter(id => {
          const before = appsById.get(id);
          const after = nextById.get(id);
          return before && after && before.name === after.name &&
            isCriticalApp(before) === isCriticalApp(after) &&
            before.standardPlan?.token === after.standardPlan?.token &&
            before.silentPlan?.token === after.silentPlan?.token;
        })));
        setFocusedId(prev => prev && nextById.has(prev) ? prev : null);
      } catch (err) {
        if (seq !== appsReqSeqRef.current) return;
        setApps([]);
        setSelectedIds(new Set());
        setFocusedId(null);
        setAppError("加载应用列表失败：" + (err instanceof Error ? err.message : String(err)));
      } finally {
        if (seq === appsReqSeqRef.current) setLoadingApps(false);
      }
    },
    [appsById, settings.includeSystem, settings.scanDrives]
  );

  const fetchRecovery = useCallback(async () => {
    const seq = ++recoveryReqSeqRef.current;
    setLoadingRecovery(true);
    setRecoveryError("");
    try {
      const list = await bridge.listRecovery();
      if (seq !== recoveryReqSeqRef.current) return;
      if (!Array.isArray(list)) throw new Error("宿主返回了无效的恢复列表");
      setRecoveryItems(list);
    } catch (err) {
      if (seq !== recoveryReqSeqRef.current) return;
      setRecoveryItems([]);
      setRecoveryError("加载恢复记录失败：" + (err instanceof Error ? err.message : String(err)));
    } finally {
      if (seq === recoveryReqSeqRef.current) setLoadingRecovery(false);
    }
  }, []);

  useEffect(() => {
    let live = true;
    bridge.getSystemStatus().then(value => {
      if (live) setStatus(value);
    }).catch(() => {
      if (live) showToast("读取系统状态失败，请检查桌面宿主");
    });
    fetchApps(false, settings.includeSystem, settings.scanDrives);
    fetchRecovery();
    return () => {
      live = false;
      appsReqSeqRef.current++;
      recoveryReqSeqRef.current++;
      junkReqSeqRef.current++;
    };
  }, []);

  const updateSettings = (patch: Partial<AppSettings>) => {
    const next = { ...settings, ...patch };
    setSettings(next);
    if (patch.includeSystem !== undefined || patch.scanDrives !== undefined) {
      invalidateJunk();
      fetchApps(true, next.includeSystem, next.scanDrives);
    }
  };

  const handleToggleSelect = (id: string, shiftKey: boolean, orderedIds: string[]) => {
    if (loadingApps) return;
    const clicked = appsById.get(id);
    if (shiftKey && clicked && (isCriticalApp(clicked) || isOculus(clicked))) {
      showToast("范围选择已跳过此项，如需勾选请单独点击");
      return;
    }
    // Capture before scheduling the update. React may replay the updater later.
    const anchor = anchorRef.current;
    const anchorId = anchor?.order === orderedIds ? anchor.id : null;
    setSelectedIds(prev => computeRangeSelection(prev, orderedIds, anchorId, id, shiftKey, appsById));
    setFocusedId(id);
    anchorRef.current = { id, order: orderedIds };
  };

  const invalidateJunk = () => {
    junkReqSeqRef.current++;
    setScanningJunk(false);
    setJunkTargetLabel("");
    setJunkItems([]);
    setJunkSelection(new Set());
    setJunkError("");
  };

  const scanJunk = async (label: string, scan: () => Promise<JunkItem[]>) => {
    if (busy) return;
    invalidateJunk();
    const seq = junkReqSeqRef.current;
    setProgress(null);
    setActiveView("junk");
    setScanningJunk(true);
    setJunkTargetLabel(label);
    try {
      const found = await scan();
      if (seq !== junkReqSeqRef.current) return;
      if (!Array.isArray(found)) throw new Error("宿主返回了无效的扫描结果");
      setJunkItems(found);
      setJunkSelection(reconcileJunkSelection(new Set(), new Set(), found).nextSelected);
    } catch (err) {
      if (seq !== junkReqSeqRef.current) return;
      setJunkError("残留扫描失败：" + (err instanceof Error ? err.message : String(err)));
    } finally {
      if (seq === junkReqSeqRef.current) setScanningJunk(false);
    }
  };

  const selectedApps = useMemo(
    () => selectedIds.size ? apps.filter(a => selectedIds.has(a.id)).sort((a, b) => b.sizeKb - a.sizeKb) : [],
    [apps, selectedIds]
  );
  const hiddenCount = useMemo(() => countHiddenSelected(selectedIds, appList.filtered), [selectedIds, appList.filtered]);
  const focusedApp = selectedApps.length === 1 ? selectedApps[0] :
    appList.filtered.find(a => a.id === focusedId) ?? appList.filtered[0] ?? null;
  const actionsBlocked = loadingApps || hiddenCount > 0 || busy;
  const handleScanJunkByApps = (targets: AppItem[]) => {
    if (actionsBlocked || !targets.length) return;
    const label = targets.length === 1 ? targets[0].name : `${targets[0].name} 等 ${targets.length} 个应用`;
    return scanJunk(label, () => bridge.scanJunkByApps(targets.map(a => a.id)));
  };

  return (
    <div
      className="h-screen w-screen flex flex-col overflow-hidden"
      style={{ backgroundColor: "var(--bg-base)", color: "var(--ink-primary)" }}
    >
      <TopBar
        busy={busy}
        onToast={showToast}
        activeView={activeView}
        onSelectView={(v) => {
          if (busy) return;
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
              list={appList}
              error={appError}
              hiddenSelectedCount={hiddenCount}
              loading={loadingApps}
              progress={progress?.channel === "scanApps" ? progress : null}
              query={query}
              onQueryChange={setQuery}
              searchInputRef={searchInputRef}
              selectedIds={selectedIds}
              focusedId={selectedApps.length > 1 ? null : focusedApp?.id ?? null}
              includeSystem={settings.includeSystem}
              onToggleIncludeSystem={(v) => updateSettings({ includeSystem: v })}
              onFocusApp={id => {
                if (selectedIds.size && (selectedIds.size > 1 || !selectedIds.has(id))) {
                  showToast("当前操作以勾选项为准，请先清空已选再查看其他应用");
                  return;
                }
                setFocusedId(id);
              }}
              onToggleSelect={handleToggleSelect}
              onSetSelectedIds={ids => {
                anchorRef.current = null;
                setSelectedIds(ids);
              }}
              onRefresh={() => {
                invalidateJunk();
                fetchApps(true);
              }}
            />
            <DetailStage
              key={focusedApp?.id}
              actionsBlocked={actionsBlocked}
              focusedApp={focusedApp}
              selectedApps={selectedApps}
              defaultSilent={settings.defaultSilent}
              defaultAutoJunk={settings.autoScanJunk}
              onRemoveFromSelection={(id) => {
                anchorRef.current = null;
                setSelectedIds((prev) => {
                  const next = new Set(prev);
                  next.delete(id);
                  return next;
                });
              }}
              onClearSelection={() => {
                anchorRef.current = null;
                setSelectedIds(new Set());
              }}
              onUninstall={(targetApps, silent) => {
                if (actionsBlocked || !targetApps.length) return;
                setProgress(null);
                setUninstallModal({ apps: targetApps, silent });
              }}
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
            error={junkError}
            selectedIds={junkSelection}
            setSelectedIds={setJunkSelection}
            onInvalidate={invalidateJunk}
            onBusy={setBusy}
            onScanByName={(name, publisher) => scanJunk(name, () => bridge.scanJunkByName(name, publisher))}
            onCleaned={(res, submittedIds) => {
              const removedList = res.cleanedIds ?? (res.ok ? submittedIds : []);
              if (removedList.length > 0) {
                const submitted = new Set(submittedIds);
                const removed = new Set(removedList.filter(id => submitted.has(id)));
                setJunkSelection(prev => new Set([...prev].filter(id => !removed.has(id))));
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
            error={recoveryError}
            onBusy={setBusy}
            loading={loadingRecovery}
            status={status}
            onRefresh={fetchRecovery}
            onRestored={() => {
              invalidateJunk();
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
            onToast={showToast}
          />
        )}
      </main>

      {uninstallModal && (
        <UninstallModal
          apps={uninstallModal.apps}
          initialSilent={uninstallModal.silent}
          defaultAutoScanJunk={settings.autoScanJunk}
          liveProgress={progress?.channel === "uninstall" || progress?.channel === "scanJunk" ? progress : null}
          onClose={() => setUninstallModal(null)}
          onCompleted={() => {
            invalidateJunk();
            setSelectedIds(new Set());
            fetchApps(true);
            fetchRecovery();
          }}
          onToast={showToast}
        />
      )}

      {toast && (
        <div
          role="status"
          className="max-w-[90vw] break-all pointer-events-none fixed bottom-5 right-6 z-50 px-4 py-2 rounded-full text-[12.5px] font-medium animate-in"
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
