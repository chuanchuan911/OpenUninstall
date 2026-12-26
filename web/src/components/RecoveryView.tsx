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
import { Dialog } from "./Dialog";
import { bridge } from "../lib/bridge";

interface RecoveryViewProps {
  items: RecoveryItem[];
  error: string;
  onBusy: (busy: boolean) => void;
  loading: boolean;
  status: SystemStatus | null;
  onRefresh: () => void;
  onRestored?: () => void;
  onToast: (msg: string) => void;
}

export function RecoveryView({
  items,
  error,
  onBusy,
  loading,
  status,
  onRefresh,
  onRestored,
  onToast,
}: RecoveryViewProps) {
  const [busyId, setBusyId] = useState<string | null>(null);
  const busyRef = useRef(false);
  const [lastResult, setLastResult] = useState<{ item: RecoveryItem; res: RestoreResult; apply: boolean } | null>(null);

  const [confirmItem, setConfirmItem] = useState<RecoveryItem | null>(null);
  // A refreshed list creates new objects, even when an id and path are reused.
  const preview = !loading && lastResult && !lastResult.apply && lastResult.res.dryRun &&
    lastResult.res.ok === true && !lastResult.res.busy && lastResult.res.failed === 0 &&
    items.includes(lastResult.item) ? lastResult : null;
  const confirming = preview && confirmItem === preview.item ? preview : null;

  const runRestore = async (item: RecoveryItem, apply: boolean) => {
    if (busyRef.current || loading || !items.includes(item)) return;
    if (apply && confirming?.item !== item) return;
    busyRef.current = true;
    onBusy(true);
    setBusyId(item.id + (apply ? ":apply" : ":dry"));
    setConfirmItem(null);
    setLastResult(null);
    try {
      const res = await bridge.restoreRecovery(item.filePath, item.kind, apply);
      if (typeof res?.dryRun !== "boolean" || (!apply && !res.dryRun) || !Array.isArray(res.details)) {
        throw new Error("宿主返回了无效的还原结果，请刷新并核实状态");
      }
      setLastResult({ item, res, apply });
      if (apply && res.dryRun) {
        onToast("宿主复核未通过，未执行还原。" + (res.error || res.summary));
      } else if (!res.ok || res.failed || res.busy) {
        onToast(res.error || res.summary || "存在冲突或失败的项目，请查看结果");
      } else {
        onToast(apply ? `已还原「${item.targetName}」（${res.restored} 项）` : `预演完成：${res.summary}`);
      }
    } catch (err) {
      onToast(err instanceof Error ? err.message : String(err));
    } finally {
      busyRef.current = false;
      onBusy(false);
      setBusyId(null);
      if (apply) (onRestored ?? onRefresh)();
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
        <div className="flex flex-wrap items-start justify-between gap-4">
          <div>
            <h1
              className="text-[22px] font-semibold tracking-[-0.02em]"
              style={{ color: "var(--ink-primary)" }}
            >
              恢复与回滚中心
            </h1>
            <p className="text-[12.5px] mt-1" style={{ color: "var(--ink-muted)" }}>
              请先预演并检查冲突，预演通过后方可确认还原。备份仅覆盖记录中的项目。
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
              disabled={loading || !!busyId}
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
              历史记录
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
              注册表备份
            </div>
            <div className="text-[24px] font-semibold tabular-nums mt-0.5" style={{ color: "var(--ink-primary)" }}>
              {regCount}
            </div>
          </div>
        </div>

        {/* Dry-Run / Restore Feedback */}
        {lastResult && (lastResult.apply || (!loading && items.includes(lastResult.item))) && (
          <div
            role="status"
            className="rounded-xl border p-4 space-y-2 break-all"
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
                  {lastResult.apply ? (lastResult.res.dryRun ? "复核未通过，未执行还原" : "还原结果") : "预演校验"} · {lastResult.item.targetName}
                </span>
              </div>
              <span className="text-[12px]" style={{ color: "var(--ink-secondary)" }}>
                {lastResult.res.summary}
              </span>
            </div>
            {lastResult.res.error && <p style={{ color: "var(--danger)" }}>{lastResult.res.error}</p>}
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
        {loading ? <p role="status">正在读取恢复记录…</p> : error ? (
          <p role="alert" className="break-all" style={{ color: "var(--danger)" }}>{error}</p>
        ) : items.length === 0 ? (
          <div className="py-20 flex flex-col items-center justify-center text-center gap-2">
            <History className="w-7 h-7 opacity-30 mb-1" style={{ color: "var(--ink-muted)" }} />
            <div className="text-[14px] font-medium" style={{ color: "var(--ink-secondary)" }}>
              暂无历史备份或清理批次
            </div>
            <div className="text-[12px]" style={{ color: "var(--ink-muted)" }}>
              此处显示已生成的注册表备份和清理批次清单。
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
                  className="py-4 flex flex-wrap items-center justify-between gap-4 break-all"
                  style={{ borderColor: "var(--hairline)" }}
                >
                  <div className="flex items-start gap-3.5 min-w-[150px] flex-1">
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
                      <div className="text-[11px] mono select-text break-all mt-1" style={{ color: "var(--ink-muted)" }}>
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
                      disabled={busyId !== null || preview?.item !== item}
                      title={preview?.item === item ? "检查预演结果并确认还原" : "请先预演此记录"}
                      onClick={() => setConfirmItem(item)}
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
      {confirming && (
        <Dialog titleId="restore-title" onDismiss={() => setConfirmItem(null)}>
          <div className="rounded-2xl p-6 space-y-4 max-h-[90dvh] overflow-y-auto break-all" style={{ backgroundColor: "var(--bg-elevated)", boxShadow: "var(--shadow-popover)" }}>
            <h2 id="restore-title" className="font-semibold text-[16px]">确认还原「{confirming.item.targetName}」</h2>
            <p>{confirming.item.kindLabel} · {confirming.item.created}</p>
            <p className="mono select-text text-[12px]">{confirming.item.filePath}</p>
            <p>{confirming.res.summary}</p>
            <div className="mono text-[12px] max-h-44 overflow-y-auto select-text">
              {confirming.res.details.map((line, i) => <div key={i}>{line}</div>)}
            </div>
            <p style={{ color: "var(--warning)" }}>此操作将写入文件或注册表。预演后目标状态可能发生变化，请核对记录。</p>
            <div className="flex gap-3 justify-end">
              <button type="button" className="p-2 cursor-pointer" onClick={() => setConfirmItem(null)}>取消</button>
              <button type="button" className="px-4 py-2 rounded-xl cursor-pointer" style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
                onClick={() => runRestore(confirming.item, true)}>确认还原</button>
            </div>
          </div>
        </Dialog>
      )}
    </div>
  );
}
