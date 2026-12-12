import { useState } from "react";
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
  onToast: (msg: string) => void;
}

export function RecoveryView({
  items,
  loading,
  status,
  onRefresh,
  onToast,
}: RecoveryViewProps) {
  const [busyId, setBusyId] = useState<string | null>(null);
  const [lastResult, setLastResult] = useState<{ item: RecoveryItem; res: RestoreResult } | null>(null);

  const runRestore = async (item: RecoveryItem, apply: boolean) => {
    setBusyId(item.id + (apply ? ":apply" : ":dry"));
    try {
      const res = await bridge.restoreRecovery(item.filePath, item.kind, apply);
      setLastResult({ item, res });
      if (apply && res.ok) {
        onToast(`已成功还原「${item.targetName}」（${res.restored} 项）`);
        onRefresh();
      } else if (!apply) {
        onToast(`预演完成：${res.summary}`);
      } else {
        onToast(res.error || "部分项目还原失败");
      }
    } catch (err) {
      onToast(err instanceof Error ? err.message : String(err));
    } finally {
      setBusyId(null);
    }
  };

  const batchCount = items.filter((i) => i.kind === "batch").length;
  const regCount = items.filter((i) => i.kind !== "batch").length;

  return (
    <div className="flex-1 flex flex-col min-w-0 h-full overflow-hidden">
      {/* Header */}
      <div
        className="px-5 pt-4 pb-4 border-b flex items-center justify-between gap-3 shrink-0"
        style={{
          backgroundColor: "var(--bg-canvas)",
          borderColor: "var(--border-subtle)",
        }}
      >
        <div>
          <h1 className="text-[17px] font-semibold tracking-tight" style={{ color: "var(--text-primary)" }}>
            恢复与回滚中心
          </h1>
          <p className="text-[12px] mt-0.5" style={{ color: "var(--text-muted)" }}>
            每次清理生成的批次回收站（manifest.json）与卸载前注册表全类型快照均集中于此，支持先预演校验再一键还原
          </p>
        </div>

        <div className="flex items-center gap-2 shrink-0">
          {status?.trashDir && (
            <button
              type="button"
              onClick={() => bridge.openFolder(status.trashDir)}
              className="h-8 px-3 rounded-lg border text-[12px] flex items-center gap-1.5 cursor-pointer"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-secondary)",
              }}
            >
              <FolderOpen className="w-3.5 h-3.5" />
              <span>打开回收站</span>
            </button>
          )}
          {status?.backupDir && (
            <button
              type="button"
              onClick={() => bridge.openFolder(status.backupDir)}
              className="h-8 px-3 rounded-lg border text-[12px] flex items-center gap-1.5 cursor-pointer"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-secondary)",
              }}
            >
              <FolderOpen className="w-3.5 h-3.5" />
              <span>打开备份目录</span>
            </button>
          )}
          <button
            type="button"
            onClick={onRefresh}
            disabled={loading}
            className="h-8 px-3 rounded-lg border text-[12px] font-medium flex items-center gap-1.5 cursor-pointer"
            style={{
              backgroundColor: "var(--bg-surface)",
              borderColor: "var(--border-main)",
              color: "var(--text-primary)",
            }}
          >
            <RefreshCw className={`w-3.5 h-3.5 ${loading ? "animate-spin" : ""}`} />
            <span>刷新</span>
          </button>
        </div>
      </div>

      {/* Content */}
      <div className="flex-1 overflow-y-auto p-5 space-y-4">
        {/* Stats Row */}
        <div className="grid grid-cols-3 gap-3">
          <StatCard label="可恢复记录总数" value={String(items.length)} />
          <StatCard label="清理批次清单 (manifest.json)" value={String(batchCount)} accent />
          <StatCard label="注册表无损快照 (.regbak.json)" value={String(regCount)} />
        </div>

        {/* Last Dry-Run / Restore Feedback */}
        {lastResult && (
          <div
            className="rounded-xl border p-4 space-y-2"
            style={{
              backgroundColor: "var(--bg-surface)",
              borderColor: lastResult.res.ok ? "var(--accent-border)" : "var(--danger)",
            }}
          >
            <div className="flex items-center justify-between gap-2">
              <div className="flex items-center gap-2">
                {lastResult.res.ok ? (
                  <CheckCircle2 className="w-4.5 h-4.5" style={{ color: "var(--success)" }} />
                ) : (
                  <XCircle className="w-4.5 h-4.5" style={{ color: "var(--danger)" }} />
                )}
                <span className="font-semibold text-[13px]" style={{ color: "var(--text-primary)" }}>
                  {lastResult.res.dryRun ? "预演校验结果" : "还原执行结果"} · {lastResult.item.targetName}
                </span>
              </div>
              <span className="text-[12px]" style={{ color: "var(--text-secondary)" }}>
                {lastResult.res.summary}
              </span>
            </div>
            {lastResult.res.details.length > 0 && (
              <div
                className="rounded-lg border p-2.5 max-h-36 overflow-y-auto mono text-[11px] space-y-1"
                style={{
                  backgroundColor: "var(--bg-input)",
                  borderColor: "var(--border-subtle)",
                  color: "var(--text-secondary)",
                }}
              >
                {lastResult.res.details.map((line, i) => (
                  <div key={i} className="break-all">
                    {line}
                  </div>
                ))}
              </div>
            )}
          </div>
        )}

        {/* List */}
        {items.length === 0 ? (
          <div
            className="rounded-2xl border py-16 flex flex-col items-center justify-center gap-2.5 text-center"
            style={{
              backgroundColor: "var(--bg-surface)",
              borderColor: "var(--border-subtle)",
            }}
          >
            <History className="w-9 h-9" style={{ color: "var(--text-muted)" }} />
            <div className="text-[14px] font-medium" style={{ color: "var(--text-primary)" }}>
              暂无历史清理批次或注册表快照
            </div>
            <div className="text-[12px] max-w-md" style={{ color: "var(--text-muted)" }}>
              当您执行程序卸载或安全残留清理时，所有备份快照和批次回收站清单将自动记录在这里。
            </div>
          </div>
        ) : (
          <div className="space-y-2.5">
            {items.map((item) => {
              const isBatch = item.kind === "batch";
              const dryBusy = busyId === item.id + ":dry";
              const applyBusy = busyId === item.id + ":apply";
              return (
                <div
                  key={item.id}
                  className="rounded-xl border p-4 flex items-center justify-between gap-4"
                  style={{
                    backgroundColor: "var(--bg-surface)",
                    borderColor: "var(--border-subtle)",
                  }}
                >
                  <div className="flex items-start gap-3 min-w-0 flex-1">
                    <div
                      className="w-9 h-9 rounded-xl flex items-center justify-center shrink-0 mt-0.5"
                      style={{
                        backgroundColor: isBatch ? "var(--accent-soft)" : "var(--warning-soft)",
                        color: isBatch ? "var(--accent)" : "var(--warning)",
                      }}
                    >
                      {isBatch ? <ArchiveRestore className="w-4.5 h-4.5" /> : <Database className="w-4.5 h-4.5" />}
                    </div>
                    <div className="min-w-0 flex-1">
                      <div className="flex items-center gap-2 flex-wrap">
                        <span className="font-semibold text-[13.5px] truncate" style={{ color: "var(--text-primary)" }}>
                          {item.targetName}
                        </span>
                        <span
                          className="text-[11px] px-2 py-0.5 rounded-md font-medium"
                          style={{
                            backgroundColor: isBatch ? "var(--accent-soft)" : "var(--warning-soft)",
                            color: isBatch ? "var(--accent)" : "var(--warning)",
                          }}
                        >
                          {item.kindLabel}
                        </span>
                        <span className="text-[11.5px] tabular-nums" style={{ color: "var(--text-muted)" }}>
                          {item.created}
                        </span>
                      </div>
                      <div className="text-[12px] mt-1" style={{ color: "var(--text-secondary)" }}>
                        {item.summary}
                        {item.sizeKb > 0 ? ` · 体积 ${formatSizeKb(item.sizeKb)}` : ""}
                      </div>
                      <div className="text-[11px] mono truncate mt-1" style={{ color: "var(--text-muted)" }}>
                        {item.filePath}
                      </div>
                    </div>
                  </div>

                  <div className="flex items-center gap-2 shrink-0">
                    <button
                      type="button"
                      disabled={busyId !== null}
                      onClick={() => runRestore(item, false)}
                      className="h-8.5 px-3 rounded-xl border text-[12px] font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-50"
                      style={{
                        backgroundColor: "var(--bg-elevated)",
                        borderColor: "var(--border-main)",
                        color: "var(--text-primary)",
                      }}
                    >
                      {dryBusy ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Eye className="w-3.5 h-3.5" />}
                      <span>预演校验</span>
                    </button>
                    <button
                      type="button"
                      disabled={busyId !== null}
                      onClick={() => runRestore(item, true)}
                      className="h-8.5 px-3.5 rounded-xl text-[12px] font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-50"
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
                      <span>一键还原</span>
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

function StatCard({ label, value, accent }: { label: string; value: string; accent?: boolean }) {
  return (
    <div
      className="rounded-xl border p-3.5"
      style={{
        backgroundColor: "var(--bg-surface)",
        borderColor: "var(--border-subtle)",
      }}
    >
      <div className="text-[11.5px]" style={{ color: "var(--text-muted)" }}>
        {label}
      </div>
      <div
        className="text-[22px] font-semibold tabular-nums mt-1"
        style={{ color: accent ? "var(--accent)" : "var(--text-primary)" }}
      >
        {value}
      </div>
    </div>
  );
}
