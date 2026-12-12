import { useMemo, useState } from "react";
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  Loader2,
  ShieldCheck,
  Sparkles,
  Trash2,
  X,
  XCircle,
  Zap,
} from "lucide-react";
import type {
  AppItem,
  CleanJunkResult,
  JunkItem,
  ProgressEvent,
  UninstallBatchResult,
} from "../types";
import { formatSizeKb } from "../lib/themes";
import { bridge } from "../lib/bridge";
import { AppIcon } from "./AppIcon";

interface UninstallModalProps {
  apps: AppItem[];
  initialSilent: boolean;
  defaultAutoScanJunk: boolean;
  liveProgress: ProgressEvent | null;
  onClose: () => void;
  onCompleted: () => void;
  onToast: (msg: string) => void;
}

type Step = "confirm" | "running" | "result" | "cleaned";

export function UninstallModal({
  apps,
  initialSilent,
  defaultAutoScanJunk,
  liveProgress,
  onClose,
  onCompleted,
  onToast,
}: UninstallModalProps) {
  const [step, setStep] = useState<Step>("confirm");
  const [silent, setSilent] = useState(initialSilent);
  const [autoScanJunk, setAutoScanJunk] = useState(defaultAutoScanJunk);
  const [result, setResult] = useState<UninstallBatchResult | null>(null);
  const [selectedJunkIds, setSelectedJunkIds] = useState<Set<string>>(new Set());
  const [cleaning, setCleaning] = useState(false);
  const [cleanResult, setCleanResult] = useState<CleanJunkResult | null>(null);
  const [errorMsg, setErrorMsg] = useState<string | null>(null);

  const totalSizeKb = useMemo(
    () => apps.reduce((acc, a) => acc + Math.max(0, a.sizeKb), 0),
    [apps]
  );

  const startUninstall = async () => {
    setStep("running");
    setErrorMsg(null);
    try {
      const res = await bridge.uninstallBatch(
        apps.map((a) => a.id),
        silent,
        autoScanJunk
      );
      setResult(res);
      const defaults = new Set<string>();
      for (const j of res.detectedJunk) {
        if (j.defaultChecked) defaults.add(j.id);
      }
      setSelectedJunkIds(defaults);
      setStep("result");
      onCompleted();
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : String(err));
      setStep("result");
    }
  };

  const handleCleanSelectedJunk = async () => {
    if (!result || selectedJunkIds.size === 0) return;
    setCleaning(true);
    try {
      const label = apps.length === 1 ? apps[0].name : `batch-${apps.length}-apps`;
      const res = await bridge.cleanJunk(Array.from(selectedJunkIds), label);
      setCleanResult(res);
      setStep("cleaned");
      onToast(`已安全清理 ${res.deleted} 项残留并生成回滚清单`);
      onCompleted();
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : String(err));
    } finally {
      setCleaning(false);
    }
  };

  const toggleJunk = (id: string) => {
    setSelectedJunkIds((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  };

  const selectedJunkSizeKb = useMemo(() => {
    if (!result) return 0;
    return result.detectedJunk
      .filter((j) => selectedJunkIds.has(j.id))
      .reduce((acc, j) => acc + Math.max(0, j.sizeKb), 0);
  }, [result, selectedJunkIds]);

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 backdrop-blur-[2px] p-4">
      <div
        className="w-full max-w-[660px] max-h-[84vh] rounded-2xl border flex flex-col overflow-hidden animate-modal"
        style={{
          backgroundColor: "var(--bg-elevated)",
          borderColor: "var(--border-main)",
          boxShadow: "var(--shadow-float)",
        }}
      >
        {/* Modal Header */}
        <div
          className="px-5 py-4 border-b flex items-center justify-between shrink-0"
          style={{ borderColor: "var(--border-subtle)" }}
        >
          <div className="flex items-center gap-2.5">
            <div
              className="w-8 h-8 rounded-xl flex items-center justify-center"
              style={{
                backgroundColor: step === "cleaned" ? "var(--success-soft)" : "var(--danger-soft)",
                color: step === "cleaned" ? "var(--success)" : "var(--danger)",
              }}
            >
              {step === "cleaned" ? (
                <CheckCircle2 className="w-4.5 h-4.5" />
              ) : (
                <Trash2 className="w-4.5 h-4.5" />
              )}
            </div>
            <div>
              <h3 className="font-semibold text-[15px]" style={{ color: "var(--text-primary)" }}>
                {step === "confirm" && `确认卸载 ${apps.length} 个程序`}
                {step === "running" && "正在执行高速卸载与残留分析…"}
                {step === "result" && "卸载完成 · 深度残留复核"}
                {step === "cleaned" && "卸载与残留清理已全部完成"}
              </h3>
              <p className="text-[11.5px]" style={{ color: "var(--text-muted)" }}>
                {step === "confirm" && `预计释放 ${formatSizeKb(totalSizeKb)}，卸载前自动无损备份注册表`}
                {step === "running" && "Win32 Job Object 实时追踪子进程树，确保完全退出后再扫残留"}
                {step === "result" && "勾选需要清理的残留项，全部移入独立批次回收站以支持一键恢复"}
                {step === "cleaned" && "可在「恢复中心」随时预演或完整还原本次清理批次"}
              </p>
            </div>
          </div>
          {step !== "running" && (
            <button
              type="button"
              onClick={onClose}
              className="w-8 h-8 rounded-lg flex items-center justify-center cursor-pointer hover:opacity-80"
              style={{ color: "var(--text-muted)" }}
            >
              <X className="w-4 h-4" />
            </button>
          )}
        </div>

        {/* Body */}
        <div className="flex-1 overflow-y-auto p-5 space-y-4">
          {step === "confirm" && (
            <>
              <div
                className="rounded-xl border divide-y max-h-[220px] overflow-y-auto"
                style={{
                  backgroundColor: "var(--bg-surface)",
                  borderColor: "var(--border-subtle)",
                }}
              >
                {apps.map((a) => (
                  <div
                    key={a.id}
                    className="px-3 py-2.5 flex items-center gap-3"
                    style={{ borderColor: "var(--border-subtle)" }}
                  >
                    <AppIcon src={a.iconUrl} name={a.name} size={28} />
                    <div className="min-w-0 flex-1">
                      <div className="text-[13px] font-medium truncate" style={{ color: "var(--text-primary)" }}>
                        {a.name}
                      </div>
                      <div className="text-[11px] truncate" style={{ color: "var(--text-muted)" }}>
                        {a.uninstallerKind} · {a.publisher || "未知发布商"}
                      </div>
                    </div>
                    <div className="text-[12px] tabular-nums shrink-0" style={{ color: "var(--text-secondary)" }}>
                      {formatSizeKb(a.sizeKb)}
                    </div>
                  </div>
                ))}
              </div>

              <div className="grid grid-cols-1 sm:grid-cols-2 gap-2.5">
                <OptionCard
                  checked={silent}
                  onChange={setSilent}
                  icon={Zap}
                  title="极速静默卸载"
                  desc="自动追加 MSI/NSIS/Inno 静默参数，减少反复点击弹窗"
                />
                <OptionCard
                  checked={autoScanJunk}
                  onChange={setAutoScanJunk}
                  icon={Sparkles}
                  title="卸载后自动深度扫残留"
                  desc="调用 BCUninstaller 残留引擎扫描目录、注册表与快捷方式"
                />
              </div>

              <div
                className="rounded-xl border px-3.5 py-2.5 flex items-start gap-2.5 text-[12px]"
                style={{
                  backgroundColor: "var(--success-soft)",
                  borderColor: "color-mix(in srgb, var(--success) 30%, transparent)",
                  color: "var(--success)",
                }}
              >
                <ShieldCheck className="w-4 h-4 shrink-0 mt-0.5" />
                <div>
                  安全保护已启用：卸载前自动生成全类型无损注册表快照；后续残留文件不会永久粉碎，而是移入带 <span className="mono">manifest.json</span> 的可恢复回收站。
                </div>
              </div>
            </>
          )}

          {step === "running" && (
            <div className="py-10 flex flex-col items-center justify-center gap-4 text-center">
              <div
                className="w-12 h-12 rounded-2xl flex items-center justify-center"
                style={{ backgroundColor: "var(--accent-soft)", color: "var(--accent)" }}
              >
                <Loader2 className="w-6 h-6 animate-spin" />
              </div>
              <div className="space-y-1 max-w-md">
                <div className="text-[14px] font-medium" style={{ color: "var(--text-primary)" }}>
                  {liveProgress?.message || "正在启动卸载程序…"}
                </div>
                <div className="text-[12px]" style={{ color: "var(--text-muted)" }}>
                  若弹出系统 UAC 授权或卸载向导，请按提示完成确认
                </div>
              </div>
              <div
                className="w-full max-w-sm h-2 rounded-full overflow-hidden"
                style={{ backgroundColor: "var(--bg-surface)" }}
              >
                <div
                  className="h-full rounded-full transition-all duration-300"
                  style={{
                    backgroundColor: "var(--accent)",
                    width:
                      liveProgress && liveProgress.total > 0
                        ? `${Math.max(12, Math.round((liveProgress.current / liveProgress.total) * 100))}%`
                        : "35%",
                  }}
                />
              </div>
            </div>
          )}

          {step === "result" && (
            <>
              {errorMsg && (
                <div
                  className="rounded-xl border p-3 text-[12.5px] flex items-center gap-2"
                  style={{
                    backgroundColor: "var(--danger-soft)",
                    borderColor: "var(--danger)",
                    color: "var(--danger)",
                  }}
                >
                  <AlertTriangle className="w-4 h-4 shrink-0" />
                  <span>{errorMsg}</span>
                </div>
              )}

              {result && (
                <div className="space-y-2">
                  <div className="text-[12px] font-semibold" style={{ color: "var(--text-secondary)" }}>
                    卸载执行报告
                  </div>
                  <div
                    className="rounded-xl border divide-y"
                    style={{
                      backgroundColor: "var(--bg-surface)",
                      borderColor: "var(--border-subtle)",
                    }}
                  >
                    {result.results.map((r) => (
                      <div
                        key={r.appId}
                        className="px-3 py-2 flex items-center justify-between gap-2 text-[12.5px]"
                        style={{ borderColor: "var(--border-subtle)" }}
                      >
                        <div className="flex items-center gap-2 min-w-0">
                          {r.ok ? (
                            <CheckCircle2 className="w-4 h-4 shrink-0" style={{ color: "var(--success)" }} />
                          ) : (
                            <XCircle className="w-4 h-4 shrink-0" style={{ color: "var(--danger)" }} />
                          )}
                          <span className="font-medium truncate" style={{ color: "var(--text-primary)" }}>
                            {r.appName}
                          </span>
                        </div>
                        <span
                          className="text-[11.5px] shrink-0"
                          style={{ color: r.ok ? "var(--success)" : "var(--danger)" }}
                        >
                          {r.ok ? "卸载成功" : r.error || `退出码 ${r.exitCode}`}
                        </span>
                      </div>
                    ))}
                  </div>
                </div>
              )}

              {result && result.detectedJunk.length > 0 ? (
                <div className="space-y-2">
                  <div className="flex items-center justify-between">
                    <span className="text-[12px] font-semibold" style={{ color: "var(--text-secondary)" }}>
                      发现 {result.detectedJunk.length} 项深度残留（默认仅勾选高置信安全项）
                    </span>
                    <span className="text-[11.5px] tabular-nums" style={{ color: "var(--accent)" }}>
                      已选 {selectedJunkIds.size} 项 · {formatSizeKb(selectedJunkSizeKb)}
                    </span>
                  </div>
                  <div
                    className="rounded-xl border divide-y max-h-[240px] overflow-y-auto"
                    style={{
                      backgroundColor: "var(--bg-surface)",
                      borderColor: "var(--border-subtle)",
                    }}
                  >
                    {result.detectedJunk.map((j: JunkItem) => {
                      const checked = selectedJunkIds.has(j.id);
                      return (
                        <div
                          key={j.id}
                          onClick={() => j.safetyAllowed && toggleJunk(j.id)}
                          className="px-3 py-2 flex items-start gap-2.5 cursor-pointer"
                          style={{
                            borderColor: "var(--border-subtle)",
                            opacity: j.safetyAllowed ? 1 : 0.5,
                          }}
                        >
                          <div
                            className="mt-0.5 w-4 h-4 rounded border flex items-center justify-center shrink-0"
                            style={{
                              backgroundColor: checked ? "var(--accent)" : "transparent",
                              borderColor: checked ? "var(--accent)" : "var(--border-main)",
                              color: "var(--accent-fg)",
                            }}
                          >
                            {checked && <Check className="w-2.5 h-2.5 stroke-[3]" />}
                          </div>
                          <div className="min-w-0 flex-1">
                            <div className="flex items-center gap-1.5 flex-wrap">
                              <span
                                className="text-[10.5px] px-1.5 py-0.2 rounded font-medium"
                                style={{
                                  backgroundColor:
                                    j.confidence === "veryGood" || j.confidence === "good"
                                      ? "var(--success-soft)"
                                      : "var(--warning-soft)",
                                  color:
                                    j.confidence === "veryGood" || j.confidence === "good"
                                      ? "var(--success)"
                                      : "var(--warning)",
                                }}
                              >
                                {j.confidenceLabel}
                              </span>
                              <span className="text-[11px]" style={{ color: "var(--text-muted)" }}>
                                {j.kindLabel}
                              </span>
                              {j.sizeKb > 0 && (
                                <span className="text-[11px] tabular-nums ml-auto" style={{ color: "var(--text-secondary)" }}>
                                  {formatSizeKb(j.sizeKb)}
                                </span>
                              )}
                            </div>
                            <div className="text-[11.5px] mono break-all mt-0.5" style={{ color: "var(--text-primary)" }}>
                              {j.path}
                              {j.valueName ? ` => ${j.valueName}` : ""}
                            </div>
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </div>
              ) : (
                result && (
                  <div
                    className="rounded-xl border p-4 text-center text-[12.5px]"
                    style={{
                      backgroundColor: "var(--bg-surface)",
                      borderColor: "var(--border-subtle)",
                      color: "var(--text-secondary)",
                    }}
                  >
                    未检测到额外残留项，系统已保持洁净。
                  </div>
                )
              )}
            </>
          )}

          {step === "cleaned" && cleanResult && (
            <div className="py-6 text-center space-y-3">
              <div className="text-[15px] font-semibold" style={{ color: "var(--success)" }}>
                已安全移入回收站 {cleanResult.deleted} 项残留（释放 {formatSizeKb(cleanResult.freedKb)}）
              </div>
              {cleanResult.failed > 0 && (
                <div className="text-[12px]" style={{ color: "var(--warning)" }}>
                  有 {cleanResult.failed} 项被占用或由安全闸门拦截
                </div>
              )}
              <div
                className="text-[11.5px] mono rounded-xl border p-3 text-left break-all"
                style={{
                  backgroundColor: "var(--bg-surface)",
                  borderColor: "var(--border-subtle)",
                  color: "var(--text-secondary)",
                }}
              >
                回滚清单：{cleanResult.manifestPath}
              </div>
            </div>
          )}
        </div>

        {/* Footer */}
        <div
          className="px-5 py-3.5 border-t flex items-center justify-end gap-2 shrink-0"
          style={{
            backgroundColor: "var(--bg-surface)",
            borderColor: "var(--border-subtle)",
          }}
        >
          {step === "confirm" && (
            <>
              <button
                type="button"
                onClick={onClose}
                className="h-9 px-4 rounded-xl border text-[12.5px] font-medium cursor-pointer"
                style={{
                  backgroundColor: "transparent",
                  borderColor: "var(--border-main)",
                  color: "var(--text-secondary)",
                }}
              >
                取消
              </button>
              <button
                type="button"
                onClick={startUninstall}
                className="h-9 px-4 rounded-xl text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer"
                style={{ backgroundColor: "var(--danger)", color: "#ffffff" }}
              >
                <Zap className="w-4 h-4" />
                <span>开始卸载</span>
              </button>
            </>
          )}

          {step === "result" && (
            <>
              <button
                type="button"
                onClick={onClose}
                className="h-9 px-4 rounded-xl border text-[12.5px] font-medium cursor-pointer"
                style={{
                  backgroundColor: "transparent",
                  borderColor: "var(--border-main)",
                  color: "var(--text-secondary)",
                }}
              >
                暂不清理，关闭
              </button>
              {result && result.detectedJunk.length > 0 && (
                <button
                  type="button"
                  disabled={cleaning || selectedJunkIds.size === 0}
                  onClick={handleCleanSelectedJunk}
                  className="h-9 px-4 rounded-xl text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-50"
                  style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
                >
                  {cleaning ? <Loader2 className="w-4 h-4 animate-spin" /> : <Sparkles className="w-4 h-4" />}
                  <span>安全清理选中 {selectedJunkIds.size} 项</span>
                </button>
              )}
            </>
          )}

          {step === "cleaned" && (
            <button
              type="button"
              onClick={onClose}
              className="h-9 px-5 rounded-xl text-[12.5px] font-medium cursor-pointer"
              style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
            >
              完成
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

function OptionCard({
  checked,
  onChange,
  icon: Icon,
  title,
  desc,
}: {
  checked: boolean;
  onChange: (val: boolean) => void;
  icon: React.ComponentType<{ className?: string }>;
  title: string;
  desc: string;
}) {
  return (
    <button
      type="button"
      onClick={() => onChange(!checked)}
      className="rounded-xl border p-3 text-left flex items-start gap-2.5 transition-colors cursor-pointer"
      style={{
        backgroundColor: checked ? "var(--accent-soft)" : "var(--bg-surface)",
        borderColor: checked ? "var(--accent-border)" : "var(--border-subtle)",
      }}
    >
      <div
        className="w-7 h-7 rounded-lg flex items-center justify-center shrink-0 mt-0.5"
        style={{
          backgroundColor: checked ? "var(--accent)" : "var(--bg-elevated)",
          color: checked ? "var(--accent-fg)" : "var(--text-muted)",
        }}
      >
        <Icon className="w-3.5 h-3.5" />
      </div>
      <div className="min-w-0">
        <div className="text-[12.5px] font-medium" style={{ color: "var(--text-primary)" }}>
          {title}
        </div>
        <div className="text-[11px] mt-0.5 leading-relaxed" style={{ color: "var(--text-muted)" }}>
          {desc}
        </div>
      </div>
    </button>
  );
}
