import { useRef, useState } from "react";
import {
  ArchiveRestore,
  CheckCircle2,
  Database,
  Eye,
  FolderOpen,
  History,
  Loader2,
  RefreshCw,
  RotateCcw,
  XCircle,
} from "lucide-react";
import type { RecoveryItem, RestoreResult, SystemStatus } from "../types";
import { formatSizeKb } from "../lib/themes";
import { bridge } from "../lib/bridge";

interface RecoveryViewProps {
  items: RecoveryItem[];
  loading: boolean;
  status: SystemStatus | null;
  onRefresh: () => void;
  onRestored?: () => void;
  onToast: (msg: string) => void;
}

export function RecoveryView({
  items,
  loading,
  status,
  onRefresh,
  onRestored,
  onToast,
}: RecoveryViewProps) {
  const [busyId, setBusyId] = useState<string | null>(null);
  const busyRef = useRef(false);
  const [lastResult, setLastResult] = useState<{ item: RecoveryItem; res: RestoreResult } | null>(null);

  const runRestore = async (item: RecoveryItem, apply: boolean) => {
    if (busyRef.current || busyId !== null) return;
    busyRef.current = true;
    setBusyId(item.id + (apply ? ":apply" : ":dry"));
    try {
      const res = await bridge.restoreRecovery(item.filePath, item.kind, apply);
      setLastResult({ item, res });
      if (apply && res.ok) {
        onToast(`已成功还原「${item.targetName}」（${res.restored} 项）`);
        if (onRestored) onRestored();
        else onRefresh();
      } else if (!apply) {
        onToast(res.ok ? `预演完成：${res.summary}` : res.error || `预演发现问题：${res.summary}`);
      } else {
        if (res.restored > 0 && onRestored) onRestored();
        onToast(res.error || "部分项目还原失败");
      }
    } catch (err) {
      onToast(err instanceof Error ? err.message : String(err));
    } finally {
      busyRef.current = false;
      setBusyId(null);
    }
  };

  const batchCount = items.filter((i) => i.kind === "batch").length;
  const regCount = items.filter((i) => i.kind !== "batch").length;

  return (
    <div
      className="flex-1 overflow-y-auto h-full"
      style={{ backgroundColor: "var(--bg-base)" }}
    >
      <div className="max-w-[920px] mx-auto px-8 py-8 space-y-7">
        {/* Header */}
        <div className="flex items-start justify-between gap-4">
          <div>
            <h1
              className="text-[22px] font-semibold tracking-[-0.02em]"
              style={{ color: "var(--ink-primary)" }}
            >
              恢复与回滚中心
            </h1>
            <p className="text-[12.5px] mt-1" style={{ color: "var(--ink-muted)" }}>
              每次卸载前生成的注册表无损快照与残留批次回收站清单（manifest.json）均在此统一管理
            </p>
          </div>

          <div className="flex items-center gap-2 shrink-0">
            {status?.trashDir && (
              <button
                type="button"
                onClick={() =>
                  bridge
                    .openFolder(status.trashDir)
                    .catch((err) => onToast("打开回收站目录失败：" + (err instanceof Error ? err.message : String(err))))
                }
                className="h-8.5 px-3 rounded-xl border text-[12px] flex items-center gap-1.5 cursor-pointer"
                style={{
                  backgroundColor: "var(--bg-control)",
                  borderColor: "var(--hairline)",
                  color: "var(--ink-secondary)",
                }}
              >
                <FolderOpen className="w-3.5 h-3.5" />
                <span>回收站目录</span>
              </button>
            )}
            {status?.backupDir && (
              <button
                type="button"
                onClick={() =>
                  bridge
                    .openFolder(status.backupDir)
                    .catch((err) => onToast("打开备份目录失败：" + (err instanceof Error ? err.message : String(err))))
                }
                className="h-8.5 px-3 rounded-xl border text-[12px] flex items-center gap-1.5 cursor-pointer"
                style={{
                  backgroundColor: "var(--bg-control)",
                  borderColor: "var(--hairline)",
                  color: "var(--ink-secondary)",
                }}
              >
                <FolderOpen className="w-3.5 h-3.5" />
                <span>备份目录</span>
              </button>
            )}
            <button
              type="button"
              onClick={onRefresh}
              disabled={loading}
              className="w-8.5 h-8.5 rounded-xl border flex items-center justify-center cursor-pointer"
              style={{
                backgroundColor: "var(--bg-control)",
                borderColor: "var(--hairline)",
                color: "var(--ink-secondary)",
              }}
              title="刷新列表"
            >
              <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
            </button>
          </div>
        </div>

        {/* Hairline Metric Strip */}
        <div
          className="grid grid-cols-3 py-4 border-y"
          style={{ borderColor: "var(--hairline)" }}
        >
          <div className="pr-4">
            <div className="text-[11.5px]" style={{ color: "var(--ink-muted)" }}>
              可恢复总记录
            </div>
            <div className="text-[24px] font-semibold tabular-nums mt-0.5" style={{ color: "var(--ink-primary)" }}>
              {items.length}
            </div>
          </div>
          <div className="px-6 border-l" style={{ borderColor: "var(--hairline)" }}>
            <div className="text-[11.5px]" style={{ color: "var(--ink-muted)" }}>
              清理批次清单
            </div>
            <div className="text-[24px] font-semibold tabular-nums mt-0.5" style={{ color: "var(--ink-primary)" }}>
              {batchCount}
            </div>
          </div>
          <div className="pl-6 border-l" style={{ borderColor: "var(--hairline)" }}>
            <div className="text-[11.5px]" style={{ color: "var(--ink-muted)" }}>
              注册表无损快照
            </div>
            <div className="text-[24px] font-semibold tabular-nums mt-0.5" style={{ color: "var(--ink-primary)" }}>
              {regCount}
            </div>
          </div>
        </div>

        {/* Dry-Run / Restore Feedback */}
        {lastResult && (
          <div
            className="rounded-xl border p-4 space-y-2"
            style={{
              backgroundColor: "var(--bg-stage)",
              borderColor: lastResult.res.ok ? "var(--hairline-strong)" : "var(--danger)",
            }}
          >
            <div className="flex items-center justify-between gap-2">
              <div className="flex items-center gap-2">
                {lastResult.res.ok ? (
                  <CheckCircle2 className="w-4 h-4" style={{ color: "var(--success)" }} />
                ) : (
                  <XCircle className="w-4 h-4" style={{ color: "var(--danger)" }} />
                )}
                <span className="font-medium text-[13px]" style={{ color: "var(--ink-primary)" }}>
                  {lastResult.res.dryRun ? "预演校验" : "还原完成"} · {lastResult.item.targetName}
                </span>
              </div>
              <span className="text-[12px]" style={{ color: "var(--ink-secondary)" }}>
                {lastResult.res.summary}
              </span>
            </div>
            {lastResult.res.details.length > 0 && (
              <div className="mono text-[11px] space-y-0.5 max-h-32 overflow-y-auto pt-1" style={{ color: "var(--ink-muted)" }}>
                {lastResult.res.details.map((line, idx) => (
                  <div key={idx} className="break-all">
                    {line}
                  </div>
                ))}
              </div>
            )}
          </div>
        )}

        {/* Timeline List */}
        {items.length === 0 ? (
          <div className="py-20 flex flex-col items-center justify-center text-center gap-2">
            <History className="w-7 h-7 opacity-30 mb-1" style={{ color: "var(--ink-muted)" }} />
            <div className="text-[14px] font-medium" style={{ color: "var(--ink-secondary)" }}>
              暂无历史备份或清理批次
            </div>
            <div className="text-[12px]" style={{ color: "var(--ink-muted)" }}>
              执行卸载或清理残留后，系统会自动在此留下完整的可回滚记录
            </div>
          </div>
        ) : (
          <div className="divide-y" style={{ borderColor: "var(--hairline)" }}>
            {items.map((item) => {
              const isBatch = item.kind === "batch";
              const dryBusy = busyId === item.id + ":dry";
              const applyBusy = busyId === item.id + ":apply";
              return (
                <div
                  key={item.id}
                  className="py-4 flex items-center justify-between gap-4"
                  style={{ borderColor: "var(--hairline)" }}
                >
                  <div className="flex items-start gap-3.5 min-w-0 flex-1">
                    <div
                      className="w-9 h-9 rounded-xl flex items-center justify-center shrink-0 mt-0.5"
                      style={{
                        backgroundColor: "var(--bg-control)",
                        color: "var(--ink-secondary)",
                      }}
                    >
                      {isBatch ? <ArchiveRestore className="w-4 h-4" /> : <Database className="w-4 h-4" />}
                    </div>
                    <div className="min-w-0 flex-1">
                      <div className="flex items-baseline gap-2.5 flex-wrap">
                        <span className="font-medium text-[14px]" style={{ color: "var(--ink-primary)" }}>
                          {item.targetName}
                        </span>
                        <span className="text-[11.5px]" style={{ color: "var(--ink-muted)" }}>
                          {item.kindLabel} · {item.created}
                        </span>
                      </div>
                      <div className="text-[12px] mt-0.5" style={{ color: "var(--ink-secondary)" }}>
                        {item.summary}
                        {item.sizeKb > 0 ? ` · ${formatSizeKb(item.sizeKb)}` : ""}
                      </div>
                      <div className="text-[11px] mono truncate mt-1" style={{ color: "var(--ink-muted)" }}>
                        {item.filePath}
                      </div>
                    </div>
                  </div>

                  <div className="flex items-center gap-2 shrink-0">
                    <button
                      type="button"
                      disabled={busyId !== null}
                      onClick={() => runRestore(item, false)}
                      className="h-8.5 px-3 rounded-xl border text-[12px] font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-45"
                      style={{
                        backgroundColor: "var(--bg-control)",
                        borderColor: "var(--hairline)",
                        color: "var(--ink-primary)",
                      }}
                    >
                      {dryBusy ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Eye className="w-3.5 h-3.5" />}
                      <span>预演</span>
                    </button>
                    <button
                      type="button"
                      disabled={busyId !== null}
                      onClick={() => runRestore(item, true)}
                      className="h-8.5 px-3.5 rounded-xl text-[12px] font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-45"
                      style={{
                        backgroundColor: "var(--accent)",
                        color: "var(--accent-fg)",
                      }}
                    >
                      {applyBusy ? (
                        <Loader2 className="w-3.5 h-3.5 animate-spin" />
                      ) : (
                        <RotateCcw className="w-3.5 h-3.5" />
                      )}
                      <span>还原</span>
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>
    </div>
  );
}
