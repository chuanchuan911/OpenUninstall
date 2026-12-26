import { useLayoutEffect, useMemo, useRef, useState } from "react";
import { useVirtualizer } from "@tanstack/react-virtual";
import {
  ArrowUpDown,
  Check,
  Loader2,
  RefreshCw,
  Search,
  X,
} from "lucide-react";
import type { AppItem, ProgressEvent } from "../types";
import { formatSizeKb } from "../lib/themes";
import {
  computeBulkSelectableIds,
  isCriticalApp,
  toggleVisibleSafeSelection,
} from "../lib/safetyLogic";
import { AppIcon } from "./AppIcon";

type FilterKey = "all" | "desktop" | "store" | "game" | "large";
type SortKey = "sizeDesc" | "nameAsc" | "dateDesc";

interface AppsViewProps {
  apps: AppItem[];
  loading: boolean;
  error: string;
  progress: ProgressEvent | null;
  query: string;
  list: ReturnType<typeof useAppList>;
  hiddenSelectedCount: number;
  onQueryChange: (q: string) => void;
  searchInputRef: React.RefObject<HTMLInputElement | null>;
  selectedIds: Set<string>;
  focusedId: string | null;
  includeSystem: boolean;
  onToggleIncludeSystem: (val: boolean) => void;
  onFocusApp: (id: string) => void;
  onToggleSelect: (id: string, shiftKey: boolean, orderedIds: string[]) => void;
  onSetSelectedIds: (ids: Set<string>) => void;
  onRefresh: () => void;
}

const SORT_LABELS: Record<SortKey, string> = {
  sizeDesc: "按体积",
  nameAsc: "按名称",
  dateDesc: "按日期",
};

const SORT_CYCLE: SortKey[] = ["sizeDesc", "nameAsc", "dateDesc"];
const byName = new Intl.Collator("zh-CN").compare;

export function useAppList(apps: AppItem[], query: string) {
  const [filter, setFilter] = useState<FilterKey>("all");
  const [sortBy, setSortBy] = useState<SortKey>("sizeDesc");
  // Keep ordering stable as a search narrows or expands. Don't sort on every keystroke.
  const sorted = useMemo(() => [...apps].sort((a, b) => {
    if (sortBy === "sizeDesc") return b.sizeKb - a.sizeKb || byName(a.name, b.name);
    if (sortBy === "dateDesc") return (b.installDate || "").localeCompare(a.installDate || "") || byName(a.name, b.name);
    return byName(a.name, b.name);
  }), [apps, sortBy]);
  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    if (!q && filter === "all") return sorted;
    return sorted.filter((a) => {
      if (filter === "desktop" && (a.source === "Store" || a.source === "Steam" || a.source === "Oculus"))
        return false;
      if (filter === "store" && a.source !== "Store") return false;
      if (filter === "game" && a.source !== "Steam" && a.source !== "Oculus") return false;
      if (filter === "large" && a.sizeKb < 500 * 1024) return false;
      if (!q) return true;
      return (
        a.name.toLowerCase().includes(q) ||
        a.publisher.toLowerCase().includes(q) ||
        a.installLocation.toLowerCase().includes(q) ||
        a.uninstallerKind.toLowerCase().includes(q)
      );
    });
  }, [sorted, filter, query]);
  return { filtered, filter, setFilter, sortBy, setSortBy };
}

export function AppsView({
  apps,
  loading,
  error,
  progress,
  query,
  list,
  hiddenSelectedCount,
  onQueryChange,
  searchInputRef,
  selectedIds,
  focusedId,
  includeSystem,
  onToggleIncludeSystem,
  onFocusApp,
  onToggleSelect,
  onSetSelectedIds,
  onRefresh,
}: AppsViewProps) {
  const { filter, setFilter, sortBy, setSortBy, filtered } = list;
  const scrollRef = useRef<HTMLDivElement>(null);

  const counts = useMemo(() => {
    let desktop = 0;
    let store = 0;
    let game = 0;
    let large = 0;
    for (const a of apps) {
      if (a.source === "Store") store++;
      else if (a.source === "Steam" || a.source === "Oculus") game++;
      else desktop++;
      if (a.sizeKb >= 500 * 1024) large++;
    }
    return { all: apps.length, desktop, store, game, large };
  }, [apps]);

  const orderedIds = useMemo(() => filtered.map((a) => a.id), [filtered]);
  const totalSizeKb = useMemo(
    () => apps.reduce((acc, a) => acc + Math.max(0, a.sizeKb), 0),
    [apps]
  );

  const anySelected = selectedIds.size > 0;
  useLayoutEffect(() => {
    if (scrollRef.current) scrollRef.current.scrollTop = 0;
  }, [filtered]);
  const safeSelectableIds = useMemo(() => computeBulkSelectableIds(filtered), [filtered]);
  const allSafeFilteredSelected = useMemo(() => safeSelectableIds.length > 0 &&
    safeSelectableIds.every((id) => selectedIds.has(id)), [safeSelectableIds, selectedIds]);
  const isFilteredView = query.trim().length > 0 || filter !== "all";

  const virtualizer = useVirtualizer({
    count: filtered.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => 58,
    overscan: 14,
  });

  const filterTabs: { key: FilterKey; label: string; count: number }[] = [
    { key: "all", label: "全部", count: counts.all },
    { key: "desktop", label: "桌面", count: counts.desktop },
    { key: "store", label: "商店", count: counts.store },
    { key: "game", label: "游戏", count: counts.game },
    { key: "large", label: "大体积", count: counts.large },
  ];

  const cycleSort = () => {
    const idx = SORT_CYCLE.indexOf(sortBy);
    setSortBy(SORT_CYCLE[(idx + 1) % SORT_CYCLE.length]);
  };

  const toggleVisibleSafe = () => {
    onSetSelectedIds(toggleVisibleSafeSelection(selectedIds, filtered));
  };

  return (
    <section
      className="flex-1 min-w-0 flex flex-col h-full overflow-hidden border-r"
      style={{
        backgroundColor: "var(--bg-base)",
        borderColor: "var(--hairline)",
      }}
    >
      {/* Top Command Search & Controls */}
      <div className="px-5 pt-4 pb-3 space-y-3 shrink-0">
        <div className="flex items-center gap-2">
          <div
            className="flex-1 min-w-0 h-9.5 rounded-xl flex items-center px-3 gap-2.5 border transition-colors"
            style={{
              backgroundColor: "var(--bg-control)",
              borderColor: query ? "var(--hairline-strong)" : "transparent",
            }}
          >
            <Search className="w-4 h-4 shrink-0" style={{ color: "var(--ink-muted)" }} />
            <input
              ref={searchInputRef}
              aria-label="搜索应用、发布商或路径"
              type="text"
              value={query}
              onChange={(e) => onQueryChange(e.target.value)}
              placeholder={`搜索 ${apps.length || "已装"} 个应用、发布商或路径…`}
              className="w-full bg-transparent text-[13px] outline-none"
              style={{ color: "var(--ink-primary)" }}
            />
            {query ? (
              <button
                type="button"
                onClick={() => onQueryChange("")}
                className="p-0.5 rounded hover:opacity-75 cursor-pointer"
                style={{ color: "var(--ink-muted)" }}
                title="清空搜索"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            ) : (
              <span
                className="text-[10.5px] px-1.5 py-0.5 rounded shrink-0"
                style={{
                  backgroundColor: "var(--bg-control)",
                  color: "var(--ink-muted)",
                }}
              >
                Ctrl F
              </span>
            )}
          </div>

          <button
            type="button"
            onClick={cycleSort}
            className="h-9.5 px-3 rounded-xl flex items-center gap-1.5 text-[12px] font-medium transition-colors cursor-pointer shrink-0"
            style={{
              backgroundColor: "var(--bg-control)",
              color: "var(--ink-secondary)",
            }}
            title="点击切换排序方式"
          >
            <ArrowUpDown className="w-3.5 h-3.5" style={{ color: "var(--ink-muted)" }} />
            <span>{SORT_LABELS[sortBy]}</span>
          </button>

          <button
            type="button"
            onClick={onRefresh}
            disabled={loading}
            className="w-9.5 h-9.5 rounded-xl flex items-center justify-center transition-colors cursor-pointer shrink-0 disabled:opacity-45"
            style={{
              backgroundColor: "var(--bg-control)",
              color: "var(--ink-secondary)",
            }}
            title="重新扫描已装程序"
          >
            <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
          </button>
        </div>

        {/* Clean Minimal Text Tabs (Zero Boxy Pills) */}
        <div
          className="flex flex-wrap items-center justify-between gap-2 pb-1 border-b"
          style={{ borderColor: "var(--hairline)" }}
        >
          <div className="flex flex-wrap items-center gap-x-5 gap-y-2">
            {filterTabs.map((t) => {
              const active = filter === t.key;
              return (
                <button
                  key={t.key}
                  type="button"
                  aria-pressed={active}
                  onClick={() => setFilter(t.key)}
                  className="relative pb-2 text-[12.5px] font-medium flex items-center gap-1.5 transition-colors cursor-pointer"
                  style={{
                    color: active ? "var(--ink-primary)" : "var(--ink-muted)",
                  }}
                >
                  <span>{t.label}</span>
                  <span className="text-[11px] tabular-nums opacity-65">{t.count}</span>
                  {active && (
                    <span
                      className="absolute left-0 right-0 -bottom-[5px] h-[2px] rounded-full"
                      style={{ backgroundColor: "var(--accent)" }}
                    />
                  )}
                </button>
              );
            })}
          </div>

          <div className="flex flex-wrap items-center gap-3 pb-2 text-[11.5px]">
            <button
              type="button"
              aria-pressed={includeSystem}
              onClick={() => onToggleIncludeSystem(!includeSystem)}
              className="transition-colors cursor-pointer"
              style={{
                color: includeSystem ? "var(--ink-primary)" : "var(--ink-muted)",
              }}
            >
              {includeSystem ? "✓ 含系统组件" : "系统组件"}
            </button>
            {isFilteredView && safeSelectableIds.length > 0 && (
              <button
                type="button"
                disabled={loading}
                onClick={toggleVisibleSafe}
                className="transition-colors cursor-pointer"
                style={{
                  color: allSafeFilteredSelected ? "var(--ink-primary)" : "var(--ink-muted)",
                }}
                title="仅选择当前筛选内的非高危普通应用（自动跳过硬件驱动与受保护系统组件）"
              >
                {allSafeFilteredSelected ? "取消当前" : `全选普通项 (${safeSelectableIds.length})`}
              </button>
            )}
            {anySelected && (
              <button
                type="button"
                onClick={() => onSetSelectedIds(new Set())}
                className="transition-colors cursor-pointer font-medium"
                style={{ color: "var(--accent)" }}
                title="清空全部已勾选应用（包含当前筛选外隐藏的勾选项）"
              >
                清空已选 ({selectedIds.size})
              </button>
            )}
          </div>
        </div>

        {error && <div role="alert" className="text-[12px] break-all" style={{ color: "var(--danger)" }}>{error}</div>}
        {hiddenSelectedCount > 0 && (
          <div
            role="status"
            className="px-3 py-1.5 rounded-lg border text-[11.5px] flex items-center justify-between gap-2"
            style={{
              backgroundColor: "var(--warning-soft)",
              borderColor: "color-mix(in srgb, var(--warning) 35%, transparent)",
              color: "var(--warning)",
            }}
          >
            <span>
              当前筛选隐藏了 {hiddenSelectedCount} 个已勾选应用，请显示全部或清空已选后再操作。
            </span>
            <button
              type="button"
              onClick={() => {
                setFilter("all");
                onQueryChange("");
              }}
              className="underline cursor-pointer shrink-0 font-medium"
            >
              显示全部
            </button>
          </div>
        )}
      </div>

      {/* Borderless Hairline List */}
      <div ref={scrollRef} role="region" aria-label="应用列表" className="flex-1 overflow-y-auto px-3">
        {loading && apps.length === 0 ? (
          <div className="h-full flex flex-col items-center justify-center gap-3 py-16">
            <Loader2 className="w-5 h-5 animate-spin" style={{ color: "var(--ink-secondary)" }} />
            <div className="text-[13.5px] font-medium" style={{ color: "var(--ink-primary)" }}>
              正在高速扫描本机应用…
            </div>
            <div className="text-[11.5px] max-w-sm truncate" style={{ color: "var(--ink-muted)" }}>
              {progress?.message || "并行扫描注册表、Microsoft Store 与 Steam"}
            </div>
          </div>
        ) : error && !apps.length ? null : filtered.length === 0 ? (
          <div className="h-full flex flex-col items-center justify-center gap-1.5 py-16">
            <div className="text-[13.5px] font-medium" style={{ color: "var(--ink-secondary)" }}>
              没有匹配的应用
            </div>
            <div className="text-[12px]" style={{ color: "var(--ink-muted)" }}>
              换个关键词或切回「全部」查看
            </div>
          </div>
        ) : (
          <div
            style={{
              height: `${virtualizer.getTotalSize() + 12}px`,
              width: "100%",
              position: "relative",
            }}
          >
            {virtualizer.getVirtualItems().map((vRow) => {
              const app = filtered[vRow.index];
              const checked = selectedIds.has(app.id);
              const focused = focusedId === app.id;
              const metaParts = [
                app.publisher || "未知发布商",
                app.uninstallerKind !== "未知" ? app.uninstallerKind : app.source,
                app.quietPossible && app.silentPlan?.allowed && !isCriticalApp(app) ? "静默" : "",
              ].filter(Boolean);

              return (
                <div
                  key={app.id}
                  style={{
                    position: "absolute",
                    top: 0,
                    left: 0,
                    width: "100%",
                    height: `${vRow.size}px`,
                    transform: `translateY(${vRow.start}px)`,
                  }}
                  className="px-1 py-[2px]"
                >
                  <div
                    className="h-full px-3 rounded-xl flex items-center gap-3.5 transition-colors cursor-pointer group"
                    style={{
                      backgroundColor: focused
                        ? "var(--bg-row-active)"
                        : checked
                        ? "var(--bg-row-hover)"
                        : "transparent",
                    }}
                    onMouseEnter={(e) => {
                      if (!focused) e.currentTarget.style.backgroundColor = "var(--bg-row-hover)";
                    }}
                    onMouseLeave={(e) => {
                      if (!focused)
                        e.currentTarget.style.backgroundColor = checked
                          ? "var(--bg-row-hover)"
                          : "transparent";
                    }}
                  >
                    {/* Minimal Circular Selection Checkbox */}
                    <button
                      type="button"
                      onClick={(e) => {
                        e.stopPropagation();
                        onToggleSelect(app.id, e.shiftKey, orderedIds);
                      }}
                      className={`w-[17px] h-[17px] rounded-full border flex items-center justify-center shrink-0 cursor-pointer transition-all ${
                        checked || anySelected
                          ? "opacity-100"
                          : "opacity-75 group-hover:opacity-100 focus-visible:opacity-100"
                      }`}
                      style={{
                        backgroundColor: checked ? "var(--accent)" : "transparent",
                        borderColor: checked ? "var(--accent)" : "var(--ink-secondary)",
                        color: "var(--accent-fg)",
                      }}
                      role="checkbox"
                      aria-checked={checked}
                      disabled={loading}
                      aria-label={`选择 ${app.name}`}
                    >
                      {checked && <Check className="w-2.5 h-2.5 stroke-[3]" />}
                    </button>

                    <button
                      type="button"
                      onClick={() => onFocusApp(app.id)}
                      aria-label={`查看 ${app.name} 详情`}
                      aria-current={focused || undefined}
                      className="flex-1 min-w-0 h-full flex items-center text-left gap-3.5 cursor-pointer"
                    >
                      {/* Real App Icon — Crisp & Clean Without Clunky Box */}
                      <AppIcon src={app.iconUrl} name={app.name} size={36} />

                      {/* Clean Typographic Title + Quiet Dot-Separated Subtitle */}
                      <div className="flex-1 min-w-0">
                        <div className="flex items-center gap-2 min-w-0">
                          <span
                            className="text-[13.5px] font-medium truncate tracking-[-0.005em]"
                            style={{ color: "var(--ink-primary)" }}
                            title={app.name}
                          >
                            {app.name}
                          </span>
                          {isCriticalApp(app) && (
                            <span
                              className="text-[10px] px-1.5 py-0.5 rounded font-medium shrink-0"
                              style={{
                                backgroundColor: "var(--danger-soft)",
                                color: "var(--danger)",
                              }}
                              title={app.riskReason || "高危硬件驱动或系统受保护组件"}
                            >
                              高危
                            </span>
                          )}
                          {!isCriticalApp(app) && app.riskLevel === "caution" && (
                            <span
                              className="text-[10px] px-1.5 py-0.5 rounded font-medium shrink-0"
                              style={{
                                backgroundColor: "var(--warning-soft)",
                                color: "var(--warning)",
                              }}
                              title={app.riskReason || "共享运行库，请谨慎卸载"}
                            >
                              谨慎
                            </span>
                          )}
                          {app.version && (
                            <span
                              className="text-[11px] tabular-nums shrink-0"
                              style={{ color: "var(--ink-muted)" }}
                            >
                              {app.version.length > 14 ? app.version.slice(0, 14) : app.version}
                            </span>
                          )}
                        </div>
                        <div
                          className="text-[11.5px] truncate mt-0.5"
                          style={{ color: "var(--ink-muted)" }}
                        >
                          {metaParts.join(" · ")}
                        </div>
                      </div>

                      {/* Right-Aligned Quiet Tabular Size & Date */}
                      <div className="text-right shrink-0 pl-2">
                        <div
                          className="text-[13px] tabular-nums font-medium"
                          style={{
                            color:
                              app.sizeKb >= 1024 * 1024
                                ? "var(--ink-primary)"
                                : "var(--ink-secondary)",
                          }}
                        >
                          {formatSizeKb(app.sizeKb)}
                        </div>
                        <div
                          className="text-[10.5px] tabular-nums mt-0.5"
                          style={{ color: "var(--ink-muted)" }}
                        >
                          {app.installDate || "—"}
                        </div>
                      </div>
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>

      {/* Subtle Bottom Status Whisper Bar */}
      <div
        className="h-9 px-5 border-t flex items-center justify-between text-[11.5px] shrink-0"
        style={{
          borderColor: "var(--hairline)",
          color: "var(--ink-muted)",
        }}
      >
        <span className="tabular-nums">
          显示 {filtered.length} / {apps.length} 个应用
        </span>
        <span className="tabular-nums">
          总计已识别 {formatSizeKb(totalSizeKb)}
        </span>
      </div>
    </section>
  );
}
