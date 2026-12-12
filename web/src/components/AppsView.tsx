import { useMemo, useRef, useState } from "react";
import { useVirtualizer } from "@tanstack/react-virtual";
import {
  ArrowDownWideNarrow,
  Check,
  Loader2,
  RefreshCw,
  Sparkles,
  Trash2,
  Zap,
  ShieldAlert,
  Play,
  X,
} from "lucide-react";
import type { AppItem, ProgressEvent } from "../types";
import { formatSizeKb } from "../lib/themes";
import { AppIcon } from "./AppIcon";

type FilterKey = "all" | "desktop" | "store" | "game" | "large" | "startup";
type SortKey = "sizeDesc" | "nameAsc" | "dateDesc";

interface AppsViewProps {
  apps: AppItem[];
  loading: boolean;
  progress: ProgressEvent | null;
  query: string;
  selectedIds: Set<string>;
  focusedId: string | null;
  includeSystem: boolean;
  onToggleIncludeSystem: (val: boolean) => void;
  onFocusApp: (id: string | null) => void;
  onToggleSelect: (id: string, shiftKey: boolean, orderedIds: string[]) => void;
  onSetSelectedIds: (ids: Set<string>) => void;
  onRefresh: () => void;
  onRequestUninstall: (apps: AppItem[], silent: boolean) => void;
  onRequestScanJunk: (apps: AppItem[]) => void;
}

const SOURCE_BADGE_MAP: Record<string, { label: string; tone: "neutral" | "accent" | "success" | "warning" }> = {
  Win32: { label: "桌面程序", tone: "neutral" },
  Store: { label: "应用商店", tone: "accent" },
  Steam: { label: "Steam", tone: "success" },
  Oculus: { label: "Oculus", tone: "success" },
  Scoop: { label: "Scoop", tone: "neutral" },
  Chocolatey: { label: "Choco", tone: "neutral" },
  Orphan: { label: "残留条目", tone: "warning" },
};

export function AppsView({
  apps,
  loading,
  progress,
  query,
  selectedIds,
  focusedId,
  includeSystem,
  onToggleIncludeSystem,
  onFocusApp,
  onToggleSelect,
  onSetSelectedIds,
  onRefresh,
  onRequestUninstall,
  onRequestScanJunk,
}: AppsViewProps) {
  const [filter, setFilter] = useState<FilterKey>("all");
  const [sortBy, setSortBy] = useState<SortKey>("sizeDesc");
  const listParentRef = useRef<HTMLDivElement>(null);

  const counts = useMemo(() => {
    let desktop = 0;
    let store = 0;
    let game = 0;
    let large = 0;
    let startup = 0;
    for (const a of apps) {
      if (a.source === "Store") store++;
      else if (a.source === "Steam" || a.source === "Oculus") game++;
      else desktop++;
      if (a.sizeKb >= 500 * 1024) large++;
      if (a.hasStartups) startup++;
    }
    return { all: apps.length, desktop, store, game, large, startup };
  }, [apps]);

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    const list = apps.filter((a) => {
      if (filter === "desktop" && (a.source === "Store" || a.source === "Steam" || a.source === "Oculus")) return false;
      if (filter === "store" && a.source !== "Store") return false;
      if (filter === "game" && a.source !== "Steam" && a.source !== "Oculus") return false;
      if (filter === "large" && a.sizeKb < 500 * 1024) return false;
      if (filter === "startup" && !a.hasStartups) return false;
      if (!q) return true;
      return (
        a.name.toLowerCase().includes(q) ||
        a.publisher.toLowerCase().includes(q) ||
        a.installLocation.toLowerCase().includes(q) ||
        a.uninstallerKind.toLowerCase().includes(q)
      );
    });

    list.sort((a, b) => {
      if (sortBy === "sizeDesc") {
        const diff = b.sizeKb - a.sizeKb;
        return diff !== 0 ? diff : a.name.localeCompare(b.name, "zh-CN");
      }
      if (sortBy === "dateDesc") {
        const d = (b.installDate || "").localeCompare(a.installDate || "");
        return d !== 0 ? d : a.name.localeCompare(b.name, "zh-CN");
      }
      return a.name.localeCompare(b.name, "zh-CN");
    });

    return list;
  }, [apps, filter, query, sortBy]);

  const orderedIds = useMemo(() => filtered.map((a) => a.id), [filtered]);

  const selectedApps = useMemo(
    () => apps.filter((a) => selectedIds.has(a.id)),
    [apps, selectedIds]
  );

  const selectedSizeKb = useMemo(
    () => selectedApps.reduce((acc, a) => acc + Math.max(0, a.sizeKb), 0),
    [selectedApps]
  );

  const allFilteredSelected =
    filtered.length > 0 && filtered.every((a) => selectedIds.has(a.id));

  const rowVirtualizer = useVirtualizer({
    count: filtered.length,
    getScrollElement: () => listParentRef.current,
    estimateSize: () => 58,
    overscan: 12,
  });

  const filters: { key: FilterKey; label: string; count: number }[] = [
    { key: "all", label: "全部", count: counts.all },
    { key: "desktop", label: "桌面程序", count: counts.desktop },
    { key: "store", label: "应用商店", count: counts.store },
    { key: "game", label: "游戏平台", count: counts.game },
    { key: "large", label: "大体积 >500MB", count: counts.large },
    { key: "startup", label: "含开机自启", count: counts.startup },
  ];

  const toggleSelectAllFiltered = () => {
    if (allFilteredSelected) {
      const next = new Set(selectedIds);
      for (const a of filtered) next.delete(a.id);
      onSetSelectedIds(next);
    } else {
      const next = new Set(selectedIds);
      for (const a of filtered) next.add(a.id);
      onSetSelectedIds(next);
    }
  };

  return (
    <div className="relative flex-1 flex flex-col min-w-0 h-full overflow-hidden">
      {/* Top Toolbar & Filters */}
      <div
        className="px-5 pt-4 pb-3 border-b space-y-3 shrink-0"
        style={{
          backgroundColor: "var(--bg-canvas)",
          borderColor: "var(--border-subtle)",
        }}
      >
        <div className="flex items-center justify-between gap-3">
          <div>
            <h1 className="text-[17px] font-semibold tracking-tight" style={{ color: "var(--text-primary)" }}>
              已安装程序
            </h1>
            <p className="text-[12px] mt-0.5 truncate" style={{ color: "var(--text-muted)" }}>
              支持多选静默批量卸载、进程树精准等待与 BCU 深度残留清扫
            </p>
          </div>
          <div className="flex items-center gap-2 shrink-0">
            <label
              className="h-8 px-2.5 rounded-lg border flex items-center gap-2 text-[12px] cursor-pointer transition-colors"
              style={{
                backgroundColor: includeSystem ? "var(--accent-soft)" : "var(--bg-surface)",
                borderColor: includeSystem ? "var(--accent-border)" : "var(--border-main)",
                color: includeSystem ? "var(--accent)" : "var(--text-secondary)",
              }}
            >
              <input
                type="checkbox"
                checked={includeSystem}
                onChange={(e) => onToggleIncludeSystem(e.target.checked)}
                className="sr-only"
              />
              <span
                className="w-3.5 h-3.5 rounded flex items-center justify-center border"
                style={{
                  backgroundColor: includeSystem ? "var(--accent)" : "transparent",
                  borderColor: includeSystem ? "var(--accent)" : "var(--text-muted)",
                  color: "var(--accent-fg)",
                }}
              >
                {includeSystem && <Check className="w-2.5 h-2.5 stroke-[3]" />}
              </span>
              <span>系统组件</span>
            </label>

            <div
              className="h-8 px-2 rounded-lg border flex items-center gap-1.5"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
              }}
            >
              <ArrowDownWideNarrow className="w-3.5 h-3.5" style={{ color: "var(--text-muted)" }} />
              <select
                value={sortBy}
                onChange={(e) => setSortBy(e.target.value as SortKey)}
                className="bg-transparent text-[12px] outline-none cursor-pointer pr-1"
                style={{ color: "var(--text-primary)" }}
              >
                <option value="sizeDesc" style={{ backgroundColor: "var(--bg-elevated)" }}>按体积从大到小</option>
                <option value="nameAsc" style={{ backgroundColor: "var(--bg-elevated)" }}>按名称 A-Z</option>
                <option value="dateDesc" style={{ backgroundColor: "var(--bg-elevated)" }}>按安装日期最新</option>
              </select>
            </div>

            <button
              type="button"
              onClick={onRefresh}
              disabled={loading}
              className="h-8 px-3 rounded-lg border flex items-center gap-1.5 text-[12px] font-medium transition-colors cursor-pointer disabled:opacity-50"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-primary)",
              }}
              title="重新全量扫描已装程序"
            >
              <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
              <span>刷新</span>
            </button>
          </div>
        </div>

        {/* Filter Chips */}
        <div className="flex items-center gap-1.5 flex-wrap">
          {filters.map((f) => {
            const active = filter === f.key;
            return (
              <button
                key={f.key}
                type="button"
                onClick={() => setFilter(f.key)}
                className="h-7 px-2.5 rounded-lg text-[12px] font-medium flex items-center gap-1.5 transition-all cursor-pointer border"
                style={{
                  backgroundColor: active ? "var(--accent)" : "var(--bg-surface)",
                  borderColor: active ? "var(--accent)" : "var(--border-subtle)",
                  color: active ? "var(--accent-fg)" : "var(--text-secondary)",
                }}
              >
                <span>{f.label}</span>
                <span
                  className="text-[11px] tabular-nums px-1 rounded"
                  style={{
                    backgroundColor: active
                      ? "rgba(255,255,255,0.18)"
                      : "color-mix(in srgb, var(--bg-canvas) 65%, transparent)",
                    color: active ? "var(--accent-fg)" : "var(--text-muted)",
                  }}
                >
                  {f.count}
                </span>
              </button>
            );
          })}
        </div>
      </div>

      {/* Table Header */}
      <div
        className="h-9 px-5 border-b flex items-center gap-3 text-[11.5px] font-medium shrink-0"
        style={{
          backgroundColor: "color-mix(in srgb, var(--bg-surface) 60%, var(--bg-canvas))",
          borderColor: "var(--border-subtle)",
          color: "var(--text-muted)",
        }}
      >
        <button
          type="button"
          onClick={toggleSelectAllFiltered}
          className="w-4.5 h-4.5 rounded flex items-center justify-center border shrink-0 cursor-pointer transition-colors"
          style={{
            backgroundColor: allFilteredSelected ? "var(--accent)" : "transparent",
            borderColor: allFilteredSelected
              ? "var(--accent)"
              : "color-mix(in srgb, var(--text-muted) 45%, var(--border-main))",
            color: "var(--accent-fg)",
          }}
          title={allFilteredSelected ? "取消全选当前列表" : "全选当前筛选结果"}
        >
          {allFilteredSelected && <Check className="w-3 h-3 stroke-[3]" />}
        </button>
        <div className="flex-1 min-w-0 pl-1">程序名称与发布商</div>
        <div className="w-24 text-left shrink-0 hidden sm:block">来源 / 类型</div>
        <div className="w-24 text-right shrink-0">占用体积</div>
        <div className="w-24 text-right shrink-0">安装日期</div>
        <div className="w-20 text-right shrink-0">快捷操作</div>
      </div>

      {/* Virtualized List Body */}
      <div ref={listParentRef} className="flex-1 overflow-y-auto px-3 py-2">
        {loading && apps.length === 0 ? (
          <div className="h-full flex flex-col items-center justify-center gap-3 py-16">
            <div
              className="w-11 h-11 rounded-2xl flex items-center justify-center"
              style={{ backgroundColor: "var(--accent-soft)", color: "var(--accent)" }}
            >
              <Loader2 className="w-5 h-5 animate-spin" />
            </div>
            <div className="text-[14px] font-medium" style={{ color: "var(--text-primary)" }}>
              正在通过 BCUninstaller 内核高速扫描已装程序…
            </div>
            <div className="text-[12px] max-w-md text-center truncate" style={{ color: "var(--text-muted)" }}>
              {progress?.message || "并行读取注册表、Microsoft Store、Steam 与启动项"}
            </div>
          </div>
        ) : filtered.length === 0 ? (
          <div className="h-full flex flex-col items-center justify-center gap-2 py-16">
            <div className="text-[14px] font-medium" style={{ color: "var(--text-secondary)" }}>
              没有找到匹配的程序
            </div>
            <div className="text-[12px]" style={{ color: "var(--text-muted)" }}>
              尝试清空搜索关键词或切换筛选标签
            </div>
          </div>
        ) : (
          <div
            style={{
              height: `${rowVirtualizer.getTotalSize() + (selectedApps.length > 0 ? 84 : 16)}px`,
              width: "100%",
              position: "relative",
            }}
          >
            {rowVirtualizer.getVirtualItems().map((vRow) => {
              const app = filtered[vRow.index];
              const isChecked = selectedIds.has(app.id);
              const isFocused = focusedId === app.id;
              const srcMeta = SOURCE_BADGE_MAP[app.source] ?? { label: app.source, tone: "neutral" };
              const isHuge = app.sizeKb >= 500 * 1024;

              return (
                <div
                  key={app.id}
                  style={{
                    position: "absolute",
                    top: 0,
                    left: 0,
                    width: "100%",
                    height: `${vRow.size - 4}px`,
                    transform: `translateY(${vRow.start}px)`,
                    backgroundColor: isFocused
                      ? "var(--accent-soft)"
                      : isChecked
                      ? "color-mix(in srgb, var(--accent) 8%, var(--bg-surface))"
                      : "var(--bg-surface)",
                    borderColor: isFocused
                      ? "var(--accent-border)"
                      : isChecked
                      ? "color-mix(in srgb, var(--accent) 26%, var(--border-subtle))"
                      : "var(--border-subtle)",
                  }}
                  onClick={() => onFocusApp(app.id)}
                  className="px-3 rounded-xl border flex items-center gap-3 transition-colors cursor-pointer group hover:brightness-105"
                >
                  {/* Checkbox */}
                  <button
                    type="button"
                    onClick={(e) => {
                      e.stopPropagation();
                      onToggleSelect(app.id, e.shiftKey, orderedIds);
                    }}
                    className="w-4.5 h-4.5 rounded flex items-center justify-center border shrink-0 cursor-pointer transition-colors"
                    style={{
                      backgroundColor: isChecked ? "var(--accent)" : "transparent",
                      borderColor: isChecked
                        ? "var(--accent)"
                        : "color-mix(in srgb, var(--text-muted) 45%, var(--border-main))",
                      color: "var(--accent-fg)",
                    }}
                    aria-label={`选择 ${app.name}`}
                  >
                    {isChecked && <Check className="w-3 h-3 stroke-[3]" />}
                  </button>

                  {/* Real App Icon */}
                  <AppIcon src={app.iconUrl} name={app.name} size={34} />

                  {/* Name & Publisher */}
                  <div className="flex-1 min-w-0">
                    <div className="flex items-center gap-1.5 min-w-0">
                      <span
                        className="font-medium text-[13px] truncate"
                        style={{ color: "var(--text-primary)" }}
                        title={app.name}
                      >
                        {app.name}
                      </span>
                      {app.version && (
                        <span
                          className="text-[11px] tabular-nums shrink-0"
                          style={{ color: "var(--text-muted)" }}
                        >
                          {app.version.length > 16 ? app.version.slice(0, 16) + "…" : app.version}
                        </span>
                      )}
                      {app.quietPossible && (
                        <span
                          className="text-[10px] px-1.5 py-0.2 rounded font-medium shrink-0 inline-flex items-center gap-0.5"
                          style={{
                            backgroundColor: "var(--success-soft)",
                            color: "var(--success)",
                          }}
                          title="支持静默免弹窗快速卸载"
                        >
                          <Zap className="w-2.5 h-2.5" />
                          静默
                        </span>
                      )}
                      {app.isProtected && (
                        <span
                          className="text-[10px] px-1.5 py-0.2 rounded font-medium shrink-0 inline-flex items-center gap-0.5"
                          style={{
                            backgroundColor: "var(--warning-soft)",
                            color: "var(--warning)",
                          }}
                          title="受保护或系统标记程序"
                        >
                          <ShieldAlert className="w-2.5 h-2.5" />
                          保护
                        </span>
                      )}
                    </div>
                    <div className="flex items-center gap-2 text-[11.5px] mt-0.5 min-w-0" style={{ color: "var(--text-muted)" }}>
                      <span className="truncate">{app.publisher || "未知发布商"}</span>
                      {app.hasStartups && (
                        <span
                          className="shrink-0 text-[10.5px] px-1.5 rounded"
                          style={{
                            backgroundColor: "var(--warning-soft)",
                            color: "var(--warning)",
                          }}
                        >
                          含自启
                        </span>
                      )}
                    </div>
                  </div>

                  {/* Source / Installer Kind */}
                  <div className="w-24 shrink-0 hidden sm:flex items-center gap-1">
                    <span
                      className="text-[11px] px-2 py-0.5 rounded-md font-medium truncate"
                      style={{
                        backgroundColor:
                          srcMeta.tone === "accent"
                            ? "var(--accent-soft)"
                            : srcMeta.tone === "success"
                            ? "var(--success-soft)"
                            : srcMeta.tone === "warning"
                            ? "var(--warning-soft)"
                            : "color-mix(in srgb, var(--bg-elevated) 85%, transparent)",
                        color:
                          srcMeta.tone === "accent"
                            ? "var(--accent)"
                            : srcMeta.tone === "success"
                            ? "var(--success)"
                            : srcMeta.tone === "warning"
                            ? "var(--warning)"
                            : "var(--text-secondary)",
                      }}
                    >
                      {app.uninstallerKind !== "未知" ? app.uninstallerKind : srcMeta.label}
                    </span>
                  </div>

                  {/* Size */}
                  <div
                    className="w-24 text-right tabular-nums text-[12.5px] shrink-0 font-medium"
                    style={{ color: isHuge ? "var(--warning)" : "var(--text-primary)" }}
                  >
                    {formatSizeKb(app.sizeKb)}
                  </div>

                  {/* Install Date */}
                  <div
                    className="w-24 text-right tabular-nums text-[12px] shrink-0"
                    style={{ color: "var(--text-muted)" }}
                  >
                    {app.installDate || "—"}
                  </div>

                  {/* Hover Quick Actions */}
                  <div className="w-20 flex items-center justify-end gap-1 shrink-0">
                    <button
                      type="button"
                      onClick={(e) => {
                        e.stopPropagation();
                        onRequestScanJunk([app]);
                      }}
                      className="w-7 h-7 rounded-lg flex items-center justify-center opacity-70 hover:opacity-100 transition-opacity cursor-pointer"
                      style={{
                        backgroundColor: "var(--bg-elevated)",
                        color: "var(--text-secondary)",
                      }}
                      title="仅扫描该程序的深度残留"
                    >
                      <Sparkles className="w-3.5 h-3.5" />
                    </button>
                    <button
                      type="button"
                      onClick={(e) => {
                        e.stopPropagation();
                        onRequestUninstall([app], true);
                      }}
                      className="w-7 h-7 rounded-lg flex items-center justify-center opacity-80 hover:opacity-100 transition-opacity cursor-pointer"
                      style={{
                        backgroundColor: "var(--danger-soft)",
                        color: "var(--danger)",
                      }}
                      title="快速卸载该程序"
                    >
                      <Trash2 className="w-3.5 h-3.5" />
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>

      {/* Floating Batch Fast Uninstall Dock (mathematically dead-center inside AppsView) */}
      {selectedApps.length > 0 && (
        <div
          className="absolute bottom-4 left-1/2 z-30 animate-dock rounded-2xl border px-4 py-2.5 flex items-center gap-3.5 whitespace-nowrap"
          style={{
            backgroundColor: "var(--bg-elevated)",
            borderColor: "var(--accent-border)",
            boxShadow: "var(--shadow-float)",
          }}
        >
          <div className="flex items-center gap-2.5 pr-2 border-r" style={{ borderColor: "var(--border-main)" }}>
            <span
              className="w-6 h-6 rounded-full text-[12px] font-semibold flex items-center justify-center tabular-nums"
              style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
            >
              {selectedApps.length}
            </span>
            <div>
              <div className="text-[12.5px] font-semibold leading-tight" style={{ color: "var(--text-primary)" }}>
                已选 {selectedApps.length} 个程序
              </div>
              <div className="text-[11px] tabular-nums" style={{ color: "var(--text-muted)" }}>
                预计释放 {formatSizeKb(selectedSizeKb)}
              </div>
            </div>
          </div>

          <div className="flex items-center gap-2">
            <button
              type="button"
              onClick={() => onRequestUninstall(selectedApps, true)}
              className="h-8.5 px-3.5 rounded-xl font-medium text-[12.5px] flex items-center gap-1.5 transition-opacity hover:opacity-90 cursor-pointer"
              style={{
                backgroundColor: "var(--danger)",
                color: "#ffffff",
              }}
            >
              <Zap className="w-3.5 h-3.5" />
              <span>极速静默卸载</span>
            </button>
            <button
              type="button"
              onClick={() => onRequestUninstall(selectedApps, false)}
              className="h-8.5 px-3 rounded-xl border font-medium text-[12px] flex items-center gap-1.5 transition-colors cursor-pointer"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-primary)",
              }}
            >
              <Play className="w-3.5 h-3.5" />
              <span>标准卸载</span>
            </button>
            <button
              type="button"
              onClick={() => onRequestScanJunk(selectedApps)}
              className="h-8.5 px-3 rounded-xl border font-medium text-[12px] flex items-center gap-1.5 transition-colors cursor-pointer"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-primary)",
              }}
            >
              <Sparkles className="w-3.5 h-3.5" />
              <span>扫残留</span>
            </button>
            <button
              type="button"
              onClick={() => onSetSelectedIds(new Set())}
              className="w-8 h-8 rounded-lg flex items-center justify-center cursor-pointer hover:opacity-80"
              style={{ color: "var(--text-muted)" }}
              title="清空勾选"
            >
              <X className="w-4 h-4" />
            </button>
          </div>
        </div>
      )}
    </div>
  );
}
