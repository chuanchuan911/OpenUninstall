import { useMemo, useState } from "react";
import {
  Check,
  Database,
  FileText,
  Folder,
  Loader2,
  Search,
  ShieldAlert,
  ShieldCheck,
  Sparkles,
  Trash2,
} from "lucide-react";
import type { CleanJunkResult, JunkItem, ProgressEvent } from "../types";
import { formatSizeKb } from "../lib/themes";
import { bridge } from "../lib/bridge";

interface JunkViewProps {
  items: JunkItem[];
  scanning: boolean;
  progress: ProgressEvent | null;
  targetLabel: string;
  onScanByName: (name: string, publisher: string) => void;
  onCleaned: (res: CleanJunkResult) => void;
  onGoToRecovery: () => void;
  onToast: (msg: string) => void;
}

type JunkFilter = "all" | "safe" | "files" | "registry";

export function JunkView({
  items,
  scanning,
  progress,
  targetLabel,
  onScanByName,
  onCleaned,
  onGoToRecovery,
  onToast,
}: JunkViewProps) {
  const [customName, setCustomName] = useState("");
  const [customPublisher, setCustomPublisher] = useState("");
  const [filter, setFilter] = useState<JunkFilter>("all");
  const [selectedIds, setSelectedIds] = useState<Set<string>>(() => {
    const set = new Set<string>();
    for (const j of items) if (j.defaultChecked) set.add(j.id);
    return set;
  });
  const [lastItemsRef, setLastItemsRef] = useState<JunkItem[]>(items);
  const [cleaning, setCleaning] = useState(false);
  const [lastClean, setLastClean] = useState<CleanJunkResult | null>(null);

  if (items !== lastItemsRef) {
    setLastItemsRef(items);
    const set = new Set<string>();
    for (const j of items) if (j.defaultChecked) set.add(j.id);
    setSelectedIds(set);
    setLastClean(null);
  }

  const filtered = useMemo(() => {
    return items.filter((j) => {
      if (filter === "safe") return j.safetyAllowed && (j.confidence === "veryGood" || j.confidence === "good");
      if (filter === "files") return j.kind === "dir" || j.kind === "file";
      if (filter === "registry") return j.kind === "regKey" || j.kind === "regValue";
      return true;
    });
  }, [items, filter]);

  const selectedSizeKb = useMemo(
    () => items.filter((j) => selectedIds.has(j.id)).reduce((acc, j) => acc + Math.max(0, j.sizeKb), 0),
    [items, selectedIds]
  );

  const toggle = (id: string) => {
    setSelectedIds((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  };

  const selectRecommended = () => {
    const next = new Set<string>();
    for (const j of items) if (j.defaultChecked && j.safetyAllowed) next.add(j.id);
    setSelectedIds(next);
  };

  const handleClean = async () => {
    if (selectedIds.size === 0) return;
    setCleaning(true);
    try {
      const res = await bridge.cleanJunk(Array.from(selectedIds), targetLabel || customName || "junk-cleanup");
      setLastClean(res);
      onCleaned(res);
      onToast(`已安全清理 ${res.deleted} 项残留`);
    } catch (err) {
      onToast(err instanceof Error ? err.message : String(err));
    } finally {
      setCleaning(false);
    }
  };

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    if (!customName.trim()) return;
    onScanByName(customName.trim(), customPublisher.trim());
  };

  return (
    <div className="flex-1 flex flex-col min-w-0 h-full overflow-hidden">
      {/* Header & Manual Scan Bar */}
      <div
        className="px-5 pt-4 pb-4 border-b space-y-3 shrink-0"
        style={{
          backgroundColor: "var(--bg-canvas)",
          borderColor: "var(--border-subtle)",
        }}
      >
        <div className="flex items-center justify-between gap-3">
          <div>
            <h1 className="text-[17px] font-semibold tracking-tight" style={{ color: "var(--text-primary)" }}>
              深度残留扫描
            </h1>
            <p className="text-[12px] mt-0.5" style={{ color: "var(--text-muted)" }}>
              由 BCUninstaller 多引擎驱动：覆盖 AppData、ProgramData、注册表软件键、服务、计划任务与快捷方式
            </p>
          </div>
          {targetLabel && (
            <span
              className="text-[12px] px-3 py-1 rounded-lg font-medium shrink-0"
              style={{
                backgroundColor: "var(--accent-soft)",
                color: "var(--accent)",
              }}
            >
              当前目标：{targetLabel}
            </span>
          )}
        </div>

        <form onSubmit={handleSubmit} className="flex items-center gap-2">
          <div
            className="flex-1 h-9 rounded-xl border flex items-center px-3 gap-2"
            style={{
              backgroundColor: "var(--bg-input)",
              borderColor: "var(--border-main)",
            }}
          >
            <Search className="w-4 h-4 shrink-0" style={{ color: "var(--text-muted)" }} />
            <input
              type="text"
              value={customName}
              onChange={(e) => setCustomName(e.target.value)}
              placeholder="输入任意已卸载软件的名称（例如：WeChat、Adobe、360…）"
              className="w-full bg-transparent text-[12.5px] outline-none"
              style={{ color: "var(--text-primary)" }}
            />
          </div>
          <input
            type="text"
            value={customPublisher}
            onChange={(e) => setCustomPublisher(e.target.value)}
            placeholder="发布商（可选）"
            className="w-44 h-9 rounded-xl border px-3 text-[12.5px] outline-none"
            style={{
              backgroundColor: "var(--bg-input)",
              borderColor: "var(--border-main)",
              color: "var(--text-primary)",
            }}
          />
          <button
            type="submit"
            disabled={scanning || !customName.trim()}
            className="h-9 px-4 rounded-xl font-medium text-[12.5px] flex items-center gap-1.5 cursor-pointer disabled:opacity-50 shrink-0"
            style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
          >
            {scanning ? <Loader2 className="w-4 h-4 animate-spin" /> : <Sparkles className="w-4 h-4" />}
            <span>开始深度扫描</span>
          </button>
        </form>

        {items.length > 0 && (
          <div className="flex items-center justify-between gap-2 flex-wrap pt-1">
            <div className="flex items-center gap-1.5">
              {(
                [
                  ["all", `全部 (${items.length})`],
                  ["safe", "高置信安全项"],
                  ["files", "文件与目录"],
                  ["registry", "注册表项"],
                ] as [JunkFilter, string][]
              ).map(([k, label]) => (
                <button
                  key={k}
                  type="button"
                  onClick={() => setFilter(k)}
                  className="h-7 px-2.5 rounded-lg text-[12px] font-medium border cursor-pointer transition-colors"
                  style={{
                    backgroundColor: filter === k ? "var(--accent)" : "var(--bg-surface)",
                    borderColor: filter === k ? "var(--accent)" : "var(--border-subtle)",
                    color: filter === k ? "var(--accent-fg)" : "var(--text-secondary)",
                  }}
                >
                  {label}
                </button>
              ))}
            </div>
            <div className="flex items-center gap-2">
              <button
                type="button"
                onClick={selectRecommended}
                className="h-7 px-2.5 rounded-lg border text-[12px] cursor-pointer"
                style={{
                  backgroundColor: "var(--bg-surface)",
                  borderColor: "var(--border-main)",
                  color: "var(--text-secondary)",
                }}
              >
                仅勾选安全推荐
              </button>
              <button
                type="button"
                onClick={() => setSelectedIds(new Set())}
                className="h-7 px-2.5 rounded-lg border text-[12px] cursor-pointer"
                style={{
                  backgroundColor: "var(--bg-surface)",
                  borderColor: "var(--border-main)",
                  color: "var(--text-muted)",
                }}
              >
                全不选
              </button>
            </div>
          </div>
        )}
      </div>

      {/* Results List */}
      <div className="flex-1 overflow-y-auto p-4 space-y-2">
        {lastClean && (
          <div
            className="rounded-xl border p-3.5 mb-2 flex items-center justify-between gap-3"
            style={{
              backgroundColor: "var(--success-soft)",
              borderColor: "color-mix(in srgb, var(--success) 35%, transparent)",
            }}
          >
            <div className="flex items-center gap-2.5" style={{ color: "var(--success)" }}>
              <ShieldCheck className="w-5 h-5 shrink-0" />
              <div>
                <div className="text-[13px] font-semibold">
                  安全清理完成：移入回收站 {lastClean.deleted} 项（释放 {formatSizeKb(lastClean.freedKb)}）
                  {lastClean.failed > 0 ? `，拦截或失败 ${lastClean.failed} 项` : ""}
                </div>
                <div className="text-[11.5px] opacity-85 mono truncate max-w-[540px]">
                  {lastClean.manifestPath}
                </div>
              </div>
            </div>
            <button
              type="button"
              onClick={onGoToRecovery}
              className="h-8 px-3 rounded-lg text-[12px] font-medium cursor-pointer shrink-0"
              style={{ backgroundColor: "var(--success)", color: "#ffffff" }}
            >
              前往恢复中心
            </button>
          </div>
        )}

        {scanning ? (
          <div className="h-full flex flex-col items-center justify-center gap-3 py-20">
            <div
              className="w-11 h-11 rounded-2xl flex items-center justify-center"
              style={{ backgroundColor: "var(--accent-soft)", color: "var(--accent)" }}
            >
              <Loader2 className="w-5 h-5 animate-spin" />
            </div>
            <div className="text-[14px] font-medium" style={{ color: "var(--text-primary)" }}>
              正在深度扫描文件、目录与注册表残留…
            </div>
            <div className="text-[12px] max-w-lg truncate" style={{ color: "var(--text-muted)" }}>
              {progress?.message || "正在比对 AppData、ProgramData、HKCU/HKLM 与系统服务"}
            </div>
          </div>
        ) : items.length === 0 ? (
          <div className="h-full flex flex-col items-center justify-center gap-3 py-16 text-center">
            <div
              className="w-14 h-14 rounded-2xl flex items-center justify-center"
              style={{ backgroundColor: "var(--bg-surface)", color: "var(--accent)" }}
            >
              <Sparkles className="w-7 h-7" />
            </div>
            <div className="space-y-1 max-w-md">
              <div className="text-[14.5px] font-semibold" style={{ color: "var(--text-primary)" }}>
                两种方式启动深度残留扫描
              </div>
              <p className="text-[12.5px] leading-relaxed" style={{ color: "var(--text-muted)" }}>
                1. 在「已装程序」勾选或点击任意程序的扫描图标，精准排查该软件关联目录与注册表。<br />
                2. 直接在上方输入已卸载旧软件的名称，一键扫除历史残留垃圾。
              </p>
            </div>
          </div>
        ) : (
          filtered.map((j) => {
            const checked = selectedIds.has(j.id);
            const isSafeConf = j.confidence === "veryGood" || j.confidence === "good";
            const KindIcon =
              j.kind === "dir"
                ? Folder
                : j.kind === "file"
                ? FileText
                : Database;

            return (
              <div
                key={j.id}
                onClick={() => j.safetyAllowed && toggle(j.id)}
                className="rounded-xl border px-3.5 py-2.5 flex items-start gap-3 transition-colors"
                style={{
                  backgroundColor: checked
                    ? "color-mix(in srgb, var(--accent) 8%, var(--bg-surface))"
                    : "var(--bg-surface)",
                  borderColor: checked ? "var(--accent-border)" : "var(--border-subtle)",
                  opacity: j.safetyAllowed ? 1 : 0.55,
                  cursor: j.safetyAllowed ? "pointer" : "not-allowed",
                }}
              >
                <div
                  className="mt-1 w-4.5 h-4.5 rounded border flex items-center justify-center shrink-0"
                  style={{
                    backgroundColor: checked ? "var(--accent)" : "transparent",
                    borderColor: checked ? "var(--accent)" : "var(--border-main)",
                    color: "var(--accent-fg)",
                  }}
                >
                  {checked && <Check className="w-3 h-3 stroke-[3]" />}
                </div>

                <div
                  className="mt-0.5 w-7 h-7 rounded-lg flex items-center justify-center shrink-0"
                  style={{
                    backgroundColor: "var(--bg-elevated)",
                    color: j.kind === "dir" || j.kind === "file" ? "var(--accent)" : "var(--warning)",
                  }}
                >
                  <KindIcon className="w-3.5 h-3.5" />
                </div>

                <div className="min-w-0 flex-1 space-y-1">
                  <div className="flex items-center gap-1.5 flex-wrap">
                    <span
                      className="text-[11px] px-1.5 py-0.5 rounded font-medium"
                      style={{
                        backgroundColor: isSafeConf ? "var(--success-soft)" : "var(--warning-soft)",
                        color: isSafeConf ? "var(--success)" : "var(--warning)",
                      }}
                    >
                      {j.confidenceLabel}
                    </span>
                    <span
                      className="text-[11px] px-1.5 py-0.5 rounded"
                      style={{
                        backgroundColor: "var(--bg-elevated)",
                        color: "var(--text-secondary)",
                      }}
                    >
                      {j.kindLabel}
                    </span>
                    {!j.safetyAllowed && (
                      <span
                        className="text-[11px] px-1.5 py-0.5 rounded inline-flex items-center gap-1 font-medium"
                        style={{
                          backgroundColor: "var(--danger-soft)",
                          color: "var(--danger)",
                        }}
                      >
                        <ShieldAlert className="w-3 h-3" />
                        安全闸门保护（{j.safetyReason}）
                      </span>
                    )}
                    {j.sizeKb > 0 && (
                      <span className="ml-auto text-[12px] font-medium tabular-nums" style={{ color: "var(--text-primary)" }}>
                        {formatSizeKb(j.sizeKb)}
                      </span>
                    )}
                  </div>

                  <div className="text-[12px] mono break-all select-text" style={{ color: "var(--text-primary)" }}>
                    {j.path}
                    {j.valueName ? ` => ${j.valueName}` : ""}
                  </div>

                  {j.detail && (
                    <div className="text-[11.5px]" style={{ color: "var(--text-muted)" }}>
                      {j.detail}
                    </div>
                  )}
                </div>
              </div>
            );
          })
        )}
      </div>

      {/* Bottom Action Bar */}
      {items.length > 0 && (
        <div
          className="px-5 py-3 border-t flex items-center justify-between gap-3 shrink-0"
          style={{
            backgroundColor: "var(--bg-sidebar)",
            borderColor: "var(--border-subtle)",
          }}
        >
          <div className="text-[12.5px] flex items-center gap-2" style={{ color: "var(--text-secondary)" }}>
            <ShieldCheck className="w-4 h-4" style={{ color: "var(--success)" }} />
            <span>
              已勾选 <strong className="tabular-nums" style={{ color: "var(--text-primary)" }}>{selectedIds.size}</strong> / {items.length} 项
              {selectedSizeKb > 0 ? ` · 预计释放 ${formatSizeKb(selectedSizeKb)}` : ""}
              （将移入独立批次回收站并备份注册表，支持一键还原）
            </span>
          </div>
          <button
            type="button"
            disabled={cleaning || selectedIds.size === 0}
            onClick={handleClean}
            className="h-9 px-4 rounded-xl font-medium text-[12.5px] flex items-center gap-1.5 cursor-pointer disabled:opacity-45 shrink-0"
            style={{ backgroundColor: "var(--danger)", color: "#ffffff" }}
          >
            {cleaning ? <Loader2 className="w-4 h-4 animate-spin" /> : <Trash2 className="w-4 h-4" />}
            <span>安全清理选中项</span>
          </button>
        </div>
      )}
    </div>
  );
}
