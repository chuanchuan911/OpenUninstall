import { useMemo, useRef, useState } from "react";
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Loader2,
  ShieldCheck,
  Sparkles,
  Terminal,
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
import { isCriticalApp, resolveEffectiveUninstallCommand } from "../lib/safetyLogic";
import { AppIcon } from "./AppIcon";

interface UninstallModalProps {
  apps: AppItem[];
  initialSilent: boolean;
  defaultAutoScanJunk: boolean;
  isElevated: boolean;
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
  isElevated,
  liveProgress,
  onClose,
  onCompleted,
  onToast,
}: UninstallModalProps) {
  const criticalApps = useMemo(() => apps.filter((a) => isCriticalApp(a)), [apps]);
  const cautionApps = useMemo(
    () => apps.filter((a) => !isCriticalApp(a) && a.riskLevel === "caution"),
    [apps]
  );
  const [step, setStep] = useState<Step>("confirm");
  const [showPreflight, setShowPreflight] = useState(() => apps.length <= 2);
  // 高危硬件驱动/系统组件默认关闭静默模式，优先走官方交互向导降低蓝屏/断网风险
  const [silent, setSilent] = useState(() => (criticalApps.length > 0 ? false : initialSilent));
  const [autoScanJunk, setAutoScanJunk] = useState(defaultAutoScanJunk);
  const [confirmProtected, setConfirmProtected] = useState(false);
  const [cancelling, setCancelling] = useState(false);
  const [result, setResult] = useState<UninstallBatchResult | null>(null);
  const [selectedJunkIds, setSelectedJunkIds] = useState<Set<string>>(new Set());
  const [cleaning, setCleaning] = useState(false);
  const [cleanResult, setCleanResult] = useState<CleanJunkResult | null>(null);
  const [errorMsg, setErrorMsg] = useState<string | null>(null);
  const inFlightRef = useRef(false);

  const totalSizeKb = useMemo(
    () => apps.reduce((acc, a) => acc + Math.max(0, a.sizeKb), 0),
    [apps]
  );

  const startUninstall = async () => {
    if (inFlightRef.current) return;
    if (criticalApps.length > 0 && !confirmProtected) return;
    inFlightRef.current = true;
    setStep("running");
    setErrorMsg(null);
    const effectiveSilent = criticalApps.length > 0 ? false : silent;
    try {
      const res = await bridge.uninstallBatch(
        apps.map((a) => a.id),
        effectiveSilent,
        autoScanJunk,
        criticalApps.length > 0 ? confirmProtected : false
      );
      setResult(res);
      const defaults = new Set<string>();
      for (const j of res.detectedJunk) {
        if (j.defaultChecked && j.safetyAllowed) defaults.add(j.id);
      }
      setSelectedJunkIds(defaults);
      setStep("result");
      onCompleted();
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : String(err));
      setStep("result");
    } finally {
      inFlightRef.current = false;
    }
  };

  const handleCleanSelectedJunk = async () => {
    if (!result || selectedJunkIds.size === 0 || inFlightRef.current) return;
    inFlightRef.current = true;
    setCleaning(true);
    try {
      const label = apps.length === 1 ? apps[0].name : `batch-${apps.length}-apps`;
      const res = await bridge.cleanJunk(Array.from(selectedJunkIds), label);
      setCleanResult(res);
      setStep("cleaned");
      if (res.ok) {
        onToast(`已安全清理 ${res.deleted} 项残留并生成回滚清单`);
      } else if (res.deleted > 0) {
        onToast(`已移入回收站 ${res.deleted} 项，${res.failed} 项失败或被拦截`);
      } else {
        onToast(res.errors[0] || `清理失败：共 ${res.failed} 项未完成`);
      }
      onCompleted();
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : String(err));
    } finally {
      inFlightRef.current = false;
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
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 backdrop-blur-[4px] p-4">
      <div
        className="w-full max-w-[620px] max-h-[82vh] rounded-2xl flex flex-col overflow-hidden animate-in"
        style={{
          backgroundColor: "var(--bg-elevated)",
          boxShadow: "var(--shadow-popover)",
        }}
      >
        <div
          className="px-6 py-4 border-b flex items-center justify-between shrink-0"
          style={{ borderColor: "var(--hairline)" }}
        >
          <div>
            <h3 className="font-semibold text-[15.5px]" style={{ color: "var(--ink-primary)" }}>
              {step === "confirm" && `确认卸载 ${apps.length} 个应用`}
              {step === "running" && "正在高速卸载并追踪子进程树…"}
              {step === "result" && "卸载完成 · 深度残留复核"}
              {step === "cleaned" && "清理完成"}
            </h3>
            <p className="text-[12px] mt-0.5" style={{ color: "var(--ink-muted)" }}>
              {step === "confirm" && `预计释放 ${formatSizeKb(totalSizeKb)}，卸载前自动无损备份注册表`}
              {step === "running" && "Win32 Job Object 确保卸载子进程全部退出后再扫残留"}
              {step === "result" && "默认仅勾选高置信安全残留，所有文件移入可回滚批次回收站"}
              {step === "cleaned" && "可在「恢复」页面随时预演校验或一键还原"}
            </p>
          </div>
          {step !== "running" && (
            <button
              type="button"
              onClick={onClose}
              className="w-7 h-7 rounded-lg flex items-center justify-center cursor-pointer hover:opacity-75"
              style={{ color: "var(--ink-muted)" }}
            >
              <X className="w-4 h-4" />
            </button>
          )}
        </div>

        <div className="flex-1 overflow-y-auto px-6 py-5 space-y-5">
          {step === "confirm" && (
            <>
              <div className="divide-y max-h-[200px] overflow-y-auto" style={{ borderColor: "var(--hairline)" }}>
                {apps.map((a) => (
                  <div
                    key={a.id}
                    className="py-2.5 flex items-center gap-3"
                    style={{ borderColor: "var(--hairline)" }}
                  >
                    <AppIcon src={a.iconUrl} name={a.name} size={28} />
                    <div className="min-w-0 flex-1">
                      <div className="text-[13px] font-medium truncate" style={{ color: "var(--ink-primary)" }}>
                        {a.name}
                      </div>
                      <div className="text-[11px] truncate" style={{ color: "var(--ink-muted)" }}>
                        {a.uninstallerKind} · {a.publisher || "未知发布商"}
                      </div>
                    </div>
                    <div className="text-[12px] tabular-nums shrink-0" style={{ color: "var(--ink-secondary)" }}>
                      {formatSizeKb(a.sizeKb)}
                    </div>
                  </div>
                ))}
              </div>

              <div className="divide-y border-y" style={{ borderColor: "var(--hairline)" }}>
                <ModalSwitch
                  label="极速静默卸载"
                  desc={
                    criticalApps.length > 0
                      ? "含高危硬件驱动/系统组件时强制关闭静默模式，必须走官方交互向导"
                      : "自动追加 MSI / NSIS / Inno / Squirrel 静默参数"
                  }
                  checked={criticalApps.length > 0 ? false : silent}
                  disabled={criticalApps.length > 0}
                  onChange={setSilent}
                />
                <ModalSwitch
                  label="卸载后自动深度扫残留"
                  desc="通过 BCUninstaller 多引擎查找剩余目录与注册表项"
                  checked={autoScanJunk}
                  onChange={setAutoScanJunk}
                />
              </div>

              {criticalApps.length > 0 && (
                <div
                  className="rounded-xl border p-3.5 space-y-2.5"
                  style={{
                    backgroundColor: "var(--danger-soft)",
                    borderColor: "color-mix(in srgb, var(--danger) 40%, transparent)",
                  }}
                >
                  <div className="flex items-start gap-2 text-[12.5px]" style={{ color: "var(--danger)" }}>
                    <AlertTriangle className="w-4 h-4 shrink-0 mt-0.5" />
                    <div className="space-y-1">
                      <div className="font-semibold">高危警告：包含硬件驱动或系统核心组件（可能导致蓝屏 / 黑屏 / 断网）</div>
                      <div className="text-[11.5px] opacity-90">
                        涉及项目：{criticalApps.map((a) => a.name).join("、")}。已自动为您取消勾选静默模式，强烈建议先确认是否真的需要卸载。
                      </div>
                    </div>
                  </div>
                  <label className="flex items-center gap-2 text-[12px] cursor-pointer" style={{ color: "var(--ink-primary)" }}>
                    <input
                      type="checkbox"
                      checked={confirmProtected}
                      onChange={(e) => setConfirmProtected(e.target.checked)}
                      className="accent-red-500"
                    />
                    <span>我已明确了解蓝屏、断网或系统异常风险，仍确认继续卸载</span>
                  </label>
                </div>
              )}

              {cautionApps.length > 0 && criticalApps.length === 0 && (
                <div
                  className="rounded-xl border p-3 flex items-start gap-2 text-[12px]"
                  style={{
                    backgroundColor: "var(--warning-soft)",
                    borderColor: "color-mix(in srgb, var(--warning) 35%, transparent)",
                    color: "var(--warning)",
                  }}
                >
                  <AlertTriangle className="w-4 h-4 shrink-0 mt-0.5" />
                  <span>
                    注意：{cautionApps.map((a) => a.name).join("、")} 属于公共共享运行库，卸载可能导致其他游戏或软件无法启动。
                  </span>
                </div>
              )}

              <div className="rounded-xl border overflow-hidden" style={{ borderColor: "var(--hairline)" }}>
                <button
                  type="button"
                  onClick={() => setShowPreflight((v) => !v)}
                  className="w-full px-3.5 py-2.5 flex items-center justify-between text-[12px] font-medium cursor-pointer"
                  style={{
                    backgroundColor: "var(--bg-control)",
                    color: "var(--ink-secondary)",
                  }}
                >
                  <span className="flex items-center gap-2">
                    <Terminal className="w-3.5 h-3.5" style={{ color: "var(--ink-muted)" }} />
                    <span>执行前预检明细（实际命令 / 注册表备份 / 权限）</span>
                  </span>
                  {showPreflight ? <ChevronDown className="w-3.5 h-3.5" /> : <ChevronRight className="w-3.5 h-3.5" />}
                </button>
                {showPreflight && (
                  <div className="divide-y max-h-[180px] overflow-y-auto px-3.5" style={{ borderColor: "var(--hairline)" }}>
                    {apps.map((a) => {
                      const effSilent = criticalApps.length > 0 ? false : silent;
                      const preview = resolveEffectiveUninstallCommand(a, effSilent, isElevated);
                      return (
                        <div key={a.id} className="py-2.5 space-y-1 text-[11px]" style={{ borderColor: "var(--hairline)" }}>
                          <div className="flex items-center justify-between gap-2">
                            <span className="font-medium truncate" style={{ color: "var(--ink-primary)" }}>
                              {a.name}
                            </span>
                            <span className="shrink-0" style={{ color: "var(--ink-muted)" }}>
                              {preview.modeLabel} · {preview.willBackupReg ? "自动备份注册表" : "无注册表键"}
                            </span>
                          </div>
                          <div className="mono break-all select-text opacity-85" style={{ color: "var(--ink-secondary)" }}>
                            {preview.command}
                          </div>
                          {preview.needsAdminHint && (
                            <div style={{ color: "var(--warning)" }}>
                              提示：该应用为系统级安装，当前非管理员模式，若卸载需要权限将弹出 UAC 确认框。
                            </div>
                          )}
                        </div>
                      );
                    })}
                  </div>
                )}
              </div>

              <div className="flex items-center gap-2 text-[12px]" style={{ color: "var(--ink-muted)" }}>
                <ShieldCheck className="w-4 h-4 shrink-0" style={{ color: "var(--success)" }} />
                <span>卸载前自动无损备份注册表，所有执行记录写入本地审计日志（audit.jsonl）</span>
              </div>
            </>
          )}

          {step === "running" && (
            <div className="py-12 flex flex-col items-center justify-center gap-4 text-center">
              <Loader2 className="w-7 h-7 animate-spin" style={{ color: "var(--ink-primary)" }} />
              <div className="space-y-1 max-w-md">
                <div className="text-[14px] font-medium" style={{ color: "var(--ink-primary)" }}>
                  {liveProgress?.message || "正在启动卸载程序…"}
                </div>
                <div className="text-[12px]" style={{ color: "var(--ink-muted)" }}>
                  如系统弹出 UAC 或卸载向导窗口，请按提示确认
                </div>
              </div>
              <div
                className="w-full max-w-xs h-1.5 rounded-full overflow-hidden"
                style={{ backgroundColor: "var(--bg-control)" }}
              >
                <div
                  className="h-full rounded-full transition-all duration-300"
                  style={{
                    backgroundColor: "var(--accent)",
                    width:
                      liveProgress && liveProgress.total > 0
                        ? `${Math.max(15, Math.round((liveProgress.current / liveProgress.total) * 100))}%`
                        : "35%",
                  }}
                />
              </div>
            </div>
          )}

          {step === "result" && (
            <>
              {errorMsg && (
                <div className="flex items-center gap-2 text-[12.5px]" style={{ color: "var(--danger)" }}>
                  <AlertTriangle className="w-4 h-4 shrink-0" />
                  <span>{errorMsg}</span>
                </div>
              )}

              {result && (
                <div className="divide-y border-y" style={{ borderColor: "var(--hairline)" }}>
                  {result.results.map((r, idx) => (
                    <div
                      key={`${r.appId || "item"}-${idx}`}
                      className="py-2.5 flex items-center justify-between gap-2 text-[12.5px]"
                      style={{ borderColor: "var(--hairline)" }}
                    >
                      <div className="flex items-center gap-2 min-w-0">
                        {r.ok ? (
                          <CheckCircle2 className="w-4 h-4 shrink-0" style={{ color: r.error ? "var(--warning)" : "var(--success)" }} />
                        ) : (
                          <XCircle className="w-4 h-4 shrink-0" style={{ color: "var(--danger)" }} />
                        )}
                        <span className="font-medium truncate" style={{ color: "var(--ink-primary)" }}>
                          {r.appName}
                        </span>
                      </div>
                      <span
                        className="text-[11.5px] shrink-0 text-right max-w-[55%] break-words"
                        style={{ color: r.ok ? (r.error ? "var(--warning)" : "var(--success)") : "var(--danger)" }}
                      >
                        {r.ok ? (r.error || "已卸载") : r.error || `退出码 ${r.exitCode}`}
                      </span>
                    </div>
                  ))}
                </div>
              )}

              {result && result.detectedJunk.length > 0 ? (
                <div className="space-y-2">
                  <div className="flex items-center justify-between text-[12px]">
                    <span className="font-medium" style={{ color: "var(--ink-secondary)" }}>
                      发现 {result.detectedJunk.length} 项深度残留
                    </span>
                    <span className="tabular-nums" style={{ color: "var(--ink-muted)" }}>
                      已选 {selectedJunkIds.size} 项 · {formatSizeKb(selectedJunkSizeKb)}
                    </span>
                  </div>
                  <div
                    className="divide-y max-h-[240px] overflow-y-auto border-y"
                    style={{ borderColor: "var(--hairline)" }}
                  >
                    {result.detectedJunk.map((j: JunkItem) => {
                      const checked = selectedJunkIds.has(j.id);
                      const isSafe = j.confidence === "veryGood" || j.confidence === "good";
                      return (
                        <div
                          key={j.id}
                          onClick={() => j.safetyAllowed && toggleJunk(j.id)}
                          className="py-2.5 flex items-start gap-2.5 cursor-pointer"
                          style={{
                            borderColor: "var(--hairline)",
                            opacity: j.safetyAllowed ? 1 : 0.45,
                          }}
                        >
                          <div
                            className="mt-0.5 w-4 h-4 rounded-full border flex items-center justify-center shrink-0"
                            style={{
                              backgroundColor: checked ? "var(--accent)" : "transparent",
                              borderColor: checked ? "var(--accent)" : "var(--hairline-strong)",
                              color: "var(--accent-fg)",
                            }}
                          >
                            {checked && <Check className="w-2.5 h-2.5 stroke-[3]" />}
                          </div>
                          <div className="min-w-0 flex-1">
                            <div className="flex items-center gap-2 text-[11px]">
                              <span
                                className="w-1.5 h-1.5 rounded-full shrink-0"
                                style={{ backgroundColor: isSafe ? "var(--success)" : "var(--warning)" }}
                              />
                              <span style={{ color: "var(--ink-secondary)" }}>
                                {j.confidenceLabel} · {j.kindLabel}
                              </span>
                              {j.sizeKb > 0 && (
                                <span className="ml-auto tabular-nums" style={{ color: "var(--ink-secondary)" }}>
                                  {formatSizeKb(j.sizeKb)}
                                </span>
                              )}
                            </div>
                            <div className="text-[11.5px] mono break-all mt-0.5" style={{ color: "var(--ink-primary)" }}>
                              {j.path}
                              {j.valueName ? ` => ${j.valueName}` : ""}
                            </div>
                            <div className="text-[11px] truncate mt-0.5" style={{ color: j.safetyAllowed ? "var(--ink-muted)" : "var(--danger)" }}>
                              {j.safetyAllowed ? j.detail : `安全闸门已拦截：${j.safetyReason}`}
                            </div>
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </div>
              ) : (
                result && (
                  <div className="py-6 text-center text-[12.5px]" style={{ color: "var(--ink-muted)" }}>
                    未发现额外残留，系统保持洁净。
                  </div>
                )
              )}
            </>
          )}

          {step === "cleaned" && cleanResult && (
            <div className="py-6 text-center space-y-2.5">
              {cleanResult.ok ? (
                <CheckCircle2 className="w-9 h-9 mx-auto" style={{ color: "var(--success)" }} />
              ) : cleanResult.deleted > 0 ? (
                <AlertTriangle className="w-9 h-9 mx-auto" style={{ color: "var(--warning)" }} />
              ) : (
                <XCircle className="w-9 h-9 mx-auto" style={{ color: "var(--danger)" }} />
              )}
              <div className="text-[15px] font-semibold" style={{ color: "var(--ink-primary)" }}>
                {cleanResult.ok
                  ? `已安全移入回收站 ${cleanResult.deleted} 项（释放 ${formatSizeKb(cleanResult.freedKb)}）`
                  : `清理完成：成功 ${cleanResult.deleted} 项，失败/拦截 ${cleanResult.failed} 项`}
              </div>
              {cleanResult.manifestPath && (
                <div className="text-[11.5px] mono break-all" style={{ color: "var(--ink-muted)" }}>
                  {cleanResult.manifestPath}
                </div>
              )}
              {cleanResult.errors && cleanResult.errors.length > 0 && (
                <div
                  className="mt-2 text-left rounded-xl border p-3 mono text-[11px] space-y-1 max-h-36 overflow-y-auto"
                  style={{
                    backgroundColor: "var(--bg-control)",
                    borderColor: "var(--hairline)",
                    color: "var(--ink-secondary)",
                  }}
                >
                  {cleanResult.errors.map((err, idx) => (
                    <div key={idx} className="break-all">
                      {err}
                    </div>
                  ))}
                </div>
              )}
            </div>
          )}
        </div>

        <div
          className="px-6 py-3.5 border-t flex items-center justify-end gap-2 shrink-0"
          style={{ borderColor: "var(--hairline)" }}
        >
          {step === "confirm" && (
            <>
              <button
                type="button"
                onClick={onClose}
                className="h-9 px-4 rounded-xl text-[12.5px] font-medium cursor-pointer"
                style={{ color: "var(--ink-secondary)" }}
              >
                取消
              </button>
              <button
                type="button"
                disabled={criticalApps.length > 0 && !confirmProtected}
                onClick={startUninstall}
                className="h-9 px-4.5 rounded-xl text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-40"
                style={{ backgroundColor: "var(--danger)", color: "#ffffff" }}
              >
                <Zap className="w-3.5 h-3.5" />
                <span>开始卸载</span>
              </button>
            </>
          )}

          {step === "running" && (
            <button
              type="button"
              disabled={cancelling}
              onClick={() => {
                setCancelling(true);
                bridge.cancelUninstall().catch(() => {});
              }}
              className="h-9 px-4 rounded-xl border text-[12.5px] font-medium cursor-pointer disabled:opacity-45"
              style={{
                backgroundColor: "var(--bg-control)",
                borderColor: "var(--hairline)",
                color: "var(--ink-secondary)",
              }}
            >
              {cancelling ? "正在停止等待…" : "停止等待 / 跳过"}
            </button>
          )}

          {step === "result" && (
            <>
              <button
                type="button"
                onClick={onClose}
                className="h-9 px-4 rounded-xl text-[12.5px] font-medium cursor-pointer"
                style={{ color: "var(--ink-secondary)" }}
              >
                关闭
              </button>
              {result && result.detectedJunk.length > 0 && (
                <button
                  type="button"
                  disabled={cleaning || selectedJunkIds.size === 0}
                  onClick={handleCleanSelectedJunk}
                  className="h-9 px-4.5 rounded-xl text-[12.5px] font-medium flex items-center gap-1.5 cursor-pointer disabled:opacity-45"
                  style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
                >
                  {cleaning ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Sparkles className="w-3.5 h-3.5" />}
                  <span>清理选中 {selectedJunkIds.size} 项</span>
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

function ModalSwitch({
  label,
  desc,
  checked,
  disabled,
  onChange,
}: {
  label: string;
  desc: string;
  checked: boolean;
  disabled?: boolean;
  onChange: (val: boolean) => void;
}) {
  return (
    <div className="py-3 flex items-center justify-between gap-4" style={{ borderColor: "var(--hairline)", opacity: disabled ? 0.55 : 1 }}>
      <div>
        <div className="text-[13px] font-medium" style={{ color: "var(--ink-primary)" }}>
          {label}
        </div>
        <div className="text-[11.5px] mt-0.5" style={{ color: "var(--ink-muted)" }}>
          {desc}
        </div>
      </div>
      <button
        type="button"
        disabled={disabled}
        onClick={() => !disabled && onChange(!checked)}
        className="w-9.5 h-5.5 rounded-full p-0.5 transition-colors cursor-pointer disabled:cursor-not-allowed shrink-0 flex items-center"
        style={{
          backgroundColor: checked ? "var(--success)" : "var(--hairline-strong)",
          justifyContent: checked ? "flex-end" : "flex-start",
        }}
      >
        <span className="w-4.5 h-4.5 rounded-full bg-white shadow-xs" />
      </button>
    </div>
  );
}
