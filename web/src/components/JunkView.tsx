import { useEffect, useMemo, useRef, useState } from "react";
import {
  AlertTriangle,
  Check,
  Database,
  FileText,
  Folder,
  Loader2,
  Search,
  ShieldCheck,
  Sparkles,
  Trash2,
} from "lucide-react";
import type { CleanJunkResult, JunkItem, ProgressEvent } from "../types";
import { formatSizeKb } from "../lib/themes";
import { bridge } from "../lib/bridge";

interface JunkViewProps {
  items: JunkItem[];
  selectedIds: Set<string>;
  setSelectedIds: React.Dispatch<React.SetStateAction<Set<string>>>;
  error: string;
  onBusy: (busy: boolean) => void;
  onInvalidate: () => void;
  scanning: boolean;
  progress: ProgressEvent | null;
  targetLabel: string;
  onScanByName: (name: string, publisher: string) => void;
  onCleaned: (res: CleanJunkResult, submittedIds: string[]) => void;
  onGoToRecovery: () => void;
  onToast: (msg: string) => void;
}

type JunkFilter = "all" | "safe" | "files" | "registry";

export function JunkView({
  items,
  selectedIds,
  setSelectedIds,
  error,
  onBusy,
  onInvalidate,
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
  const [cleaning, setCleaning] = useState(false);
  const cleaningRef = useRef(false);
  const [lastClean, setLastClean] = useState<CleanJunkResult | null>(null);
  useEffect(() => {
    if (scanning || !targetLabel) {
      setLastClean(null);
      setFilter("all");
    }
  }, [scanning, targetLabel]);

  const filtered = useMemo(() => {
    return items.filter((j) => {
      if (filter === "safe")
        return j.safetyAllowed && (j.confidence === "veryGood" || j.confidence === "good");
      if (filter === "files") return j.kind === "dir" || j.kind === "file";
      if (filter === "registry") return j.kind === "regKey" || j.kind === "regValue";
      return true;
    });
  }, [items, filter]);

  const visibleSelection = filtered.filter(j => j.safetyAllowed && selectedIds.has(j.id));
  const hidden = selectedIds.size - visibleSelection.length;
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
    for (const j of filtered) if (j.defaultChecked && j.safetyAllowed) next.add(j.id);
    setSelectedIds(next);
  };

  const handleClean = async () => {
    if (!selectedIds.size || hidden || scanning || cleaningRef.current || !targetLabel) return;
    onBusy(true);
    setLastClean(null);
    cleaningRef.current = true;
    setCleaning(true);
    const ids = visibleSelection.map(j => j.id);
    try {
      const res = await bridge.cleanJunk(ids, targetLabel);
      if (!res || !Array.isArray(res.errors)) throw new Error("宿主未返回有效清理结果");
      setLastClean(res);
      onCleaned(res, ids);
      if (res.ok) {
        onToast(`已处理 ${res.deleted} 项残留`);
      } else if (res.deleted > 0) {
        onToast(`已处理 ${res.deleted} 项，${res.failed} 项失败或被拦截`);
      } else {
        onToast(res.errors[0] || `清理失败：共 ${res.failed} 项未完成`);
      }
    } catch (err) {
      onInvalidate();
      onToast("清理状态未确认，请重新扫描。" + (err instanceof Error ? err.message : String(err)));
    } finally {
      onBusy(false);
      cleaningRef.current = false;
      setCleaning(false);
    }
  };

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    if (scanning || cleaningRef.current || !customName.trim()) return;
    setFilter("all");
    setLastClean(null);
    onScanByName(customName.trim(), customPublisher.trim());
  };

  return (
    <div
      className="flex-1 flex flex-col min-w-0 h-full overflow-hidden"
      style={{ backgroundColor: "var(--bg-base)" }}
    >
      <div className="flex-1 overflow-y-auto">
        <div className="max-w-[920px] mx-auto px-8 py-8 space-y-7">
          {/* Editorial Title + Command Search */}
          <div className="space-y-4">
            <div className="flex flex-wrap items-baseline justify-between gap-4">
              <div>
                <h1
                  className="text-[22px] font-semibold tracking-[-0.02em]"
                  style={{ color: "var(--ink-primary)" }}
                >
                  深度残留扫描
                </h1>
                <p className="text-[12.5px] mt-1" style={{ color: "var(--ink-muted)" }}>
                  排查目录、文件、注册表与快捷方式残留。请核对每个路径，移入回收站的文件仍会占用空间。
                </p>
              </div>
              {targetLabel && (
                <span className="text-[12px] min-w-0 break-all" style={{ color: "var(--ink-secondary)" }}>
                  目标：{targetLabel}
                </span>
              )}
            </div>

            <form onSubmit={handleSubmit} className="flex flex-wrap items-center gap-2">
              <div
                className="flex-1 min-w-[160px] h-10.5 rounded-xl border flex items-center px-3.5 gap-2.5"
                style={{
                  backgroundColor: "var(--bg-control)",
                  borderColor: "var(--hairline)",
                }}
              >
                <Search className="w-4 h-4 shrink-0" style={{ color: "var(--ink-muted)" }} />
                <input
                  type="text"
                  aria-label="软件名称"
                  disabled={scanning || cleaning}
                  value={customName}
                  onChange={(e) => {
                    if (targetLabel) onInvalidate();
                    setCustomName(e.target.value);
                  }}
                  placeholder="输入已卸载软件名称（例如 WeChat、Adobe、360…）"
                  className="w-full bg-transparent text-[13px] outline-none"
                  style={{ color: "var(--ink-primary)" }}
                />
              </div>
              <input
                type="text"
                aria-label="发布商"
                disabled={scanning || cleaning}
                value={customPublisher}
                onChange={(e) => {
                  if (targetLabel) onInvalidate();
                  setCustomPublisher(e.target.value);
                }}
                placeholder="发布商（可选）"
                className="w-40 h-10.5 rounded-xl border px-3.5 text-[13px] outline-none"
                style={{
                  backgroundColor: "var(--bg-control)",
                  borderColor: "var(--hairline)",
                  color: "var(--ink-primary)",
                }}
              />
              <button
                type="submit"
                disabled={scanning || cleaning || !customName.trim()}
                className="h-10.5 px-5 rounded-xl font-medium text-[13px] flex items-center gap-2 cursor-pointer disabled:opacity-45 shrink-0"
                style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
              >
                {scanning ? <Loader2 className="w-4 h-4 animate-spin" /> : <Sparkles className="w-4 h-4" />}
                <span>扫描残留</span>
              </button>
            </form>
          </div>

          {lastClean && (
            <div
              className="rounded-xl border px-4 py-3 space-y-2"
              style={{
                backgroundColor: lastClean.ok
                  ? "var(--success-soft)"
                  : lastClean.deleted > 0
                  ? "var(--warning-soft)"
                  : "var(--danger-soft)",
                borderColor: lastClean.ok
                  ? "color-mix(in srgb, var(--success) 30%, transparent)"
                  : lastClean.deleted > 0
                  ? "color-mix(in srgb, var(--warning) 35%, transparent)"
                  : "color-mix(in srgb, var(--danger) 35%, transparent)",
              }}
            >
              <div className="flex items-center justify-between gap-3">
                <div
                  className="flex items-center gap-2.5 min-w-0"
                  style={{
                    color: lastClean.ok
                      ? "var(--success)"
                      : lastClean.deleted > 0
                      ? "var(--warning)"
                      : "var(--danger)",
                  }}
                >
                  {lastClean.ok ? (
                    <ShieldCheck className="w-4.5 h-4.5 shrink-0" />
                  ) : (
                    <AlertTriangle className="w-4.5 h-4.5 shrink-0" />
                  )}
                  <div className="min-w-0">
                    <div className="text-[13px] font-medium">
                      {lastClean.ok
                        ? `已处理 ${lastClean.deleted} 项残留`
                        : `清理结果：成功 ${lastClean.deleted} 项，失败/拦截 ${lastClean.failed} 项`}
                    </div>
                    {lastClean.manifestPath && (
                      <div className="text-[11px] mono truncate opacity-80">{lastClean.manifestPath}</div>
                    )}
                  </div>
                </div>
                {lastClean.manifestPath && (
                  <button
                    type="button"
                    disabled={cleaning || scanning}
                    onClick={onGoToRecovery}
                    className="h-8 px-3.5 rounded-lg text-[12px] font-medium cursor-pointer shrink-0"
                    style={{ backgroundColor: "var(--success)", color: "#ffffff" }}
                  >
                    查看恢复
                  </button>
                )}
              </div>
              {lastClean.errors && lastClean.errors.length > 0 && (
                <div className="text-[11px] mono space-y-0.5 max-h-24 overflow-y-auto opacity-85" style={{ color: "var(--ink-secondary)" }}>
                  {lastClean.errors.slice(0, 6).map((err, idx) => (
                    <div key={idx} className="break-all">
                      {err}
                    </div>
                  ))}
                </div>
              )}
            </div>
          )}

          {scanning ? (
            <div className="py-24 flex flex-col items-center justify-center gap-3 text-center">
              <Loader2 className="w-6 h-6 animate-spin" style={{ color: "var(--ink-secondary)" }} />
              <div className="text-[14px] font-medium" style={{ color: "var(--ink-primary)" }}>
                正在深度扫描目录、文件与注册表残留…
              </div>
              <div className="text-[12px] max-w-md truncate" style={{ color: "var(--ink-muted)" }}>
                {progress?.message || "正在通过 BCUninstaller 多引擎交叉比对"}
              </div>
            </div>
          ) : error ? (
            <p role="alert" className="break-all" style={{ color: "var(--danger)" }}>{error}</p>
          ) : items.length === 0 ? (
            <div
              className="py-24 border-t flex flex-col items-center justify-center text-center gap-2"
              style={{ borderColor: "var(--hairline)" }}
            >
              <Sparkles className="w-6 h-6 opacity-35 mb-1" style={{ color: "var(--ink-muted)" }} />
              <div className="text-[14px] font-medium" style={{ color: "var(--ink-secondary)" }}>
                {targetLabel ? "当前没有可显示的残留项" : "输入软件名开始扫描，或在「应用」页面选择程序后扫描残留"}
              </div>
              <div className="text-[12px]" style={{ color: "var(--ink-muted)" }}>
                默认勾选由宿主推荐的可处理项，请先复核再清理。
              </div>
            </div>
          ) : (
            <div className="space-y-3">
              {/* Filter & Selection Strip */}
              <div
                className="flex flex-wrap items-center justify-between gap-2 pb-2 border-b"
                style={{ borderColor: "var(--hairline)" }}
              >
                <div className="flex flex-wrap items-center gap-5">
                  {(
                    [
                      ["all", `全部 ${items.length}`],
                      ["safe", "高置信安全"],
                      ["files", "文件与目录"],
                      ["registry", "注册表"],
                    ] as [JunkFilter, string][]
                  ).map(([k, label]) => (
                    <button
                      key={k}
                      type="button"
                      aria-pressed={filter === k}
                      disabled={cleaning}
                      onClick={() => setFilter(k)}
                      className="relative pb-1.5 text-[12.5px] font-medium cursor-pointer transition-colors"
                      style={{ color: filter === k ? "var(--ink-primary)" : "var(--ink-muted)" }}
                    >
                      {label}
                      {filter === k && (
                        <span
                          className="absolute left-0 right-0 -bottom-[9px] h-[2px] rounded-full"
                          style={{ backgroundColor: "var(--accent)" }}
                        />
                      )}
                    </button>
                  ))}
                </div>

                <div className="flex items-center gap-3 text-[12px]">
                  <button
                    type="button"
                    disabled={cleaning}
                    title="仅保留当前筛选中的推荐项"
                    onClick={selectRecommended}
                    className="cursor-pointer hover:opacity-80"
                    style={{ color: "var(--ink-secondary)" }}
                  >
                    仅选安全推荐
                  </button>
                  <button
                    type="button"
                    disabled={cleaning}
                    onClick={() => setSelectedIds(new Set())}
                    className="cursor-pointer hover:opacity-80"
                    style={{ color: "var(--ink-muted)" }}
                  >
                    清空
                  </button>
                </div>
              </div>

              {hidden > 0 && (
                <p role="status" className="text-[12px]" style={{ color: "var(--warning)" }}>
                  筛选隐藏了 {hidden} 个已勾选项，请显示全部复核，或仅选当前筛选的安全推荐项。
                  <button type="button" className="underline cursor-pointer" onClick={() => setFilter("all")}>显示全部</button>
                </p>
              )}
              {!filtered.length && <p className="text-[12px]">当前筛选没有匹配的残留项。</p>}

              {/* Clean Hairline Rows */}
              <div className="divide-y" style={{ borderColor: "var(--hairline)" }}>
                {filtered.map((j) => {
                  const checked = selectedIds.has(j.id);
                  const isSafe = j.confidence === "veryGood" || j.confidence === "good";
                  const Icon = j.kind === "dir" ? Folder : j.kind === "file" ? FileText : Database;
                  return (
                    <button
                      type="button"
                      role="checkbox"
                      aria-checked={checked}
                      disabled={cleaning || !j.safetyAllowed}
                      key={j.id}
                      onClick={() => toggle(j.id)}
                      className="w-full text-left py-3 px-2 flex items-start gap-3 transition-colors"
                      style={{
                        borderColor: "var(--hairline)",
                        opacity: j.safetyAllowed ? 1 : 0.45,
                        cursor: j.safetyAllowed ? "pointer" : "not-allowed",
                      }}
                    >
                      <div
                        className="mt-1 w-4 h-4 rounded-full border flex items-center justify-center shrink-0"
                        style={{
                          backgroundColor: checked ? "var(--accent)" : "transparent",
                          borderColor: checked ? "var(--accent)" : "var(--hairline-strong)",
                          color: "var(--accent-fg)",
                        }}
                      >
                        {checked && <Check className="w-2.5 h-2.5 stroke-[3]" />}
                      </div>

                      <Icon className="w-4 h-4 mt-1 shrink-0" style={{ color: "var(--ink-muted)" }} />

                      <div className="min-w-0 flex-1 space-y-0.5">
                        <div className="text-[12.5px] mono break-all select-text" style={{ color: "var(--ink-primary)" }}>
                          {j.path}
                          {j.valueName ? ` => ${j.valueName}` : ""}
                        </div>
                        <div className="flex items-center gap-2 text-[11.5px]" style={{ color: "var(--ink-muted)" }}>
                          <span
                            className="w-1.5 h-1.5 rounded-full shrink-0"
                            style={{
                              backgroundColor: !j.safetyAllowed
                                ? "var(--danger)"
                                : isSafe
                                ? "var(--success)"
                                : "var(--warning)",
                            }}
                          />
                          <span>
                            {j.safetyAllowed
                              ? `${j.confidenceLabel} · ${j.kindLabel}`
                              : `安全闸门已拦截（${j.safetyReason}）`}
                          </span>
                          {j.detail && <span className="truncate">· {j.detail}</span>}
                        </div>
                      </div>

                      {j.sizeKb > 0 && (
                        <div className="text-[12.5px] tabular-nums shrink-0 pl-2" style={{ color: "var(--ink-secondary)" }}>
                          {formatSizeKb(j.sizeKb)}
                        </div>
                      )}
                    </button>
                  );
                })}
              </div>
            </div>
          )}
        </div>
      </div>

      {/* Bottom Action Footer */}
      {items.length > 0 && (
        <div
          className="min-h-14 py-2 px-8 border-t flex flex-wrap items-center justify-between gap-2 shrink-0"
          style={{
            backgroundColor: "var(--bg-stage)",
            borderColor: "var(--hairline)",
          }}
        >
          <div className="text-[12.5px] flex items-center gap-2" style={{ color: "var(--ink-secondary)" }}>
            <ShieldCheck className="w-4 h-4" style={{ color: "var(--success)" }} />
            <span className="tabular-nums">
              已勾选 {selectedIds.size} / {items.length} 项
              {selectedSizeKb > 0 ? ` · 估算大小 ${formatSizeKb(selectedSizeKb)}` : ""}
            </span>
          </div>
          <button
            type="button"
            disabled={cleaning || scanning || !!hidden || !selectedIds.size}
            onClick={handleClean}
            className="h-9.5 px-5 rounded-xl font-medium text-[13px] flex items-center gap-1.5 cursor-pointer disabled:opacity-45"
            style={{ backgroundColor: "var(--danger)", color: "#ffffff" }}
          >
            {cleaning ? <Loader2 className="w-4 h-4 animate-spin" /> : <Trash2 className="w-4 h-4" />}
            <span>{cleaning ? "正在处理…" : "清理选中项并移入回收站"}</span>
          </button>
        </div>
      )}
    </div>
  );
}
