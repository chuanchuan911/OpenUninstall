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
import { Dialog } from "./Dialog";
import { getBatchPlan, isCriticalApp } from "../lib/safetyLogic";
import { AppIcon } from "./AppIcon";
import { useReviewPage } from "./useReviewPage";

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
  const criticalApps = useMemo(() => apps.filter((a) => isCriticalApp(a)), [apps]);
  const cautionApps = useMemo(
    () => apps.filter((a) => !isCriticalApp(a) && a.riskLevel === "caution"),
    [apps]
  );
  const [step, setStep] = useState<Step>("confirm");
  const [showPreflight, setShowPreflight] = useState(true);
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
  const cancelRef = useRef(false);
  const { effectiveSilent, entries, reason } = useMemo(() => getBatchPlan(apps, silent), [apps, silent]);
  const review = useReviewPage(apps.length, "卸载计划");
  const results = useReviewPage(result?.results.length ?? 0, "卸载结果");
  const canStart = apps.length > 0 && !reason && (!criticalApps.length || confirmProtected);
  const canClose = step !== "running" && !cleaning;

  const totalSizeKb = useMemo(
    () => apps.reduce((acc, a) => acc + Math.max(0, a.sizeKb), 0),
    [apps]
  );

  const startUninstall = async () => {
    if (inFlightRef.current || step !== "confirm" || !canStart) return;
    inFlightRef.current = true;
    setStep("running");
    setErrorMsg(null);
    const planTokens = Object.fromEntries(entries.map(({ app, plan }) => [app.id, plan!.token]));
    try {
      const res = await bridge.uninstallBatch(
        apps.map((a) => a.id),
        effectiveSilent,
        autoScanJunk,
        criticalApps.length > 0 && confirmProtected,
        planTokens
      );
      if (!Array.isArray(res?.results) || !res.results.length || !Array.isArray(res.detectedJunk)) {
        throw new Error("宿主未返回有效卸载结果，请刷新后核实状态");
      }
      const uncertain = res.results.some(r => r.timedOut || r.executionUncertain);
      // Only verified successful targets can account for a post-uninstall scan.
      const returned = new Set(res.results.map(r => r.appId));
      const removed = new Set(res.results.filter(r => r.ok === true && r.exitCode !== 3010).map(r => r.appId));
      const unexpectedJunk = res.detectedJunk.length > 0 && (
        res.results.length !== apps.length || returned.size !== apps.length ||
        apps.some(a => !returned.has(a.id)) || !removed.size ||
        res.detectedJunk.some(item => item.appId && !removed.has(item.appId))
      );
      const detectedJunk = uncertain || unexpectedJunk || !autoScanJunk ? [] : res.detectedJunk;
      if (uncertain) setErrorMsg("卸载程序可能仍在运行，已暂停清理。请核实状态后再重新扫描。");
      else if (unexpectedJunk) setErrorMsg("残留与卸载结果不一致，已暂停清理。请核实状态后再重新扫描。");
      setResult({ ...res, detectedJunk });
      const defaults = new Set<string>();
      for (const j of detectedJunk) {
        if (j.defaultChecked && j.safetyAllowed) defaults.add(j.id);
      }
      setSelectedJunkIds(defaults);
      setStep("result");
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : String(err));
      setStep("result");
    } finally {
      inFlightRef.current = false;
      onCompleted();
    }
  };

  const handleCleanSelectedJunk = async () => {
    if (!result || !selectedJunkIds.size || inFlightRef.current || step !== "result") return;
    const ids = result.detectedJunk.filter(j => j.safetyAllowed && selectedJunkIds.has(j.id)).map(j => j.id);
    if (ids.length !== selectedJunkIds.size) return;
    setErrorMsg(null);
    inFlightRef.current = true;
    setCleaning(true);
    try {
      const label = apps.length === 1 ? apps[0].name : `batch-${apps.length}-apps`;
      const res = await bridge.cleanJunk(ids, label);
      if (!res || !Array.isArray(res.errors)) throw new Error("宿主未返回有效清理结果");
      setCleanResult(res);
      setStep("cleaned");
      if (res.ok) {
        onToast(`已处理 ${res.deleted} 项残留`);
      } else if (res.deleted > 0) {
        onToast(`已处理 ${res.deleted} 项，${res.failed} 项失败或被拦截`);
      } else {
        onToast(res.errors[0] || `清理失败：共 ${res.failed} 项未完成`);
      }
    } catch (err) {
      setErrorMsg("清理状态未确认，请重新扫描后再操作。" + (err instanceof Error ? err.message : String(err)));
      setSelectedJunkIds(new Set());
      setResult(prev => prev && { ...prev, detectedJunk: [] });
    } finally {
      inFlightRef.current = false;
      setCleaning(false);
      onCompleted();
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
    <Dialog titleId="uninstall-title" onDismiss={canClose ? onClose : null}>
      <div
        className="w-full max-w-[620px] max-h-[calc(100dvh-2rem)] rounded-2xl flex flex-col overflow-hidden animate-in"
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
            <h3 id="uninstall-title" aria-live="polite" className="font-semibold text-[15.5px]" style={{ color: "var(--ink-primary)" }}>
              {step === "confirm" && `确认卸载 ${apps.length} 个应用`}
              {step === "running" && "正在处理卸载请求…"}
              {step === "result" && (result ? "卸载结果" : "未能确认卸载结果")}
              {step === "cleaned" && "清理结果"}
            </h3>
            <p className="text-[12px] mt-0.5" style={{ color: "var(--ink-muted)" }}>
              {step === "confirm" && `登记占用约 ${formatSizeKb(totalSizeKb)}，实际腾出的空间取决于卸载结果。`}
              {step === "running" && "请等待宿主返回结果。停止等待不会终止正在运行的卸载程序。"}
              {step === "result" && result && "请核对每项结果。需要清理的残留须另行确认。"}
              {step === "cleaned" && "移入回收站的文件仍占用空间，能否还原取决于备份与清单。"}
            </p>
          </div>
          {canClose && (
            <button
              aria-label="关闭卸载窗口"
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
              {review.controls && (
                <div className="space-y-1">
                  <p className="text-[12px]">应用与预检明细同步翻页。确认后将提交全部 {apps.length} 项。</p>
                  {review.controls}
                </div>
              )}
              <div key={review.start} className="divide-y max-h-[200px] overflow-y-auto" style={{ borderColor: "var(--hairline)" }}>
                {apps.slice(review.start, review.end).map((a) => (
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
                      : "请求静默模式，实际执行方式以各项宿主计划为准"
                  }
                  checked={effectiveSilent}
                  disabled={criticalApps.length > 0}
                  onChange={value => {
                    setSilent(value);
                    setShowPreflight(true);
                  }}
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
                      {apps.length > 1 && <p>宿主只允许单独卸载高危组件，请返回队列分开处理。</p>}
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

              {cautionApps.length > 0 && (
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
                    {cautionApps.map(a => `${a.name} · ${a.riskReason || "请谨慎卸载"}`).join("。")}
                  </span>
                </div>
              )}

              {reason && <p role="alert" className="text-[12px] break-all" style={{ color: "var(--danger)" }}>{reason}</p>}
              <div className="rounded-xl border overflow-hidden" style={{ borderColor: "var(--hairline)" }}>
                <button
                  type="button"
                  aria-expanded={showPreflight}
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
                  <div key={review.start} className="divide-y max-h-[180px] overflow-y-auto px-3.5" style={{ borderColor: "var(--hairline)" }}>
                    {entries.slice(review.start, review.end).map(({ app, plan, reason: blocked }) => (
                      <div key={app.id} className="py-2.5 space-y-1 text-[11.5px] break-all" style={{ borderColor: "var(--hairline)" }}>
                        <div className="font-medium">{app.name}</div>
                        {blocked ? <p style={{ color: "var(--danger)" }}>{blocked}</p> : plan && (
                          <>
                            <div style={{ color: "var(--ink-secondary)" }}>
                              {plan.modeLabel} · {plan.willBackupReg ? "计划备份卸载注册表项" : "不备份注册表"}
                            </div>
                            <div className="mono select-text whitespace-pre-wrap">{plan.command}</div>
                            {plan.reason && <p>{plan.reason}</p>}
                            {plan.needsAdminHint && (
                              <div style={{ color: "var(--warning)" }}>此操作可能需要管理员权限。</div>
                            )}
                          </>
                        )}
                      </div>
                    ))}
                  </div>
                )}
              </div>

              <div className="flex items-center gap-2 text-[12px]" style={{ color: "var(--ink-muted)" }}>
                <ShieldCheck className="w-4 h-4 shrink-0" style={{ color: "var(--success)" }} />
                <span>注册表备份无法恢复应用文件。实际备份请以卸载结果和恢复记录为准。</span>
              </div>
            </>
          )}

          {step === "running" && (
            <div role="status" className="py-12 flex flex-col items-center justify-center gap-4 text-center">
              <Loader2 className="w-7 h-7 animate-spin" style={{ color: "var(--ink-primary)" }} />
              <div className="space-y-1 max-w-md">
                <div className="text-[14px] font-medium" style={{ color: "var(--ink-primary)" }}>
                  {errorMsg || liveProgress?.message || "正在启动卸载程序…"}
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
                <div role="alert" className="flex items-center gap-2 text-[12.5px]" style={{ color: "var(--danger)" }}>
                  <AlertTriangle className="w-4 h-4 shrink-0" />
                  <span>{errorMsg}</span>
                </div>
              )}

              {result && results.controls && (
                <div className="space-y-1 text-[12px]">
                  <p>共 {result.results.length} 项，失败或待核实 {result.results.filter(r => !r.ok || r.timedOut || r.executionUncertain || r.exitCode === 3010).length} 项</p>
                  {results.controls}
                </div>
              )}
              {result && (
                <div className="divide-y border-y" style={{ borderColor: "var(--hairline)" }}>
                  {result.results.slice(results.start, results.end).map((r, idx) => (
                    <div
                      key={`${r.appId || "item"}-${idx}`}
                      className="py-2.5 flex items-center justify-between gap-2 text-[12.5px]"
                      style={{ borderColor: "var(--hairline)" }}
                    >
                      <div className="flex items-center gap-2 min-w-0">
                        {r.ok ? (
                          <CheckCircle2 className="w-4 h-4 shrink-0" style={{ color: r.error || r.exitCode === 3010 ? "var(--warning)" : "var(--success)" }} />
                        ) : (
                          <XCircle className="w-4 h-4 shrink-0" style={{ color: "var(--danger)" }} />
                        )}
                        <span className="font-medium truncate" style={{ color: "var(--ink-primary)" }}>
                          {r.appName}
                        </span>
                      </div>
                      <span
                        className="text-[11.5px] shrink-0 text-right max-w-[55%] break-words"
                        style={{ color: r.ok ? (r.error || r.exitCode === 3010 ? "var(--warning)" : "var(--success)") : "var(--danger)" }}
                      >
                        {r.error || (r.timedOut || r.executionUncertain ? "结果未确认，请核实状态" : r.exitCode === 3010 ? "请在重启后核实卸载结果" : r.ok ? "已卸载" : `退出码 ${r.exitCode}`)}
                        {r.backupPath && <span className="block select-text break-all">备份记录 · {r.backupPath}</span>}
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
                        <button
                          type="button"
                          role="checkbox"
                          aria-checked={checked}
                          disabled={!j.safetyAllowed || cleaning}
                          key={j.id}
                          onClick={() => toggleJunk(j.id)}
                          className="w-full text-left py-2.5 flex items-start gap-2.5 cursor-pointer"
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
                        </button>
                      );
                    })}
                  </div>
                </div>
              ) : (
                result && !errorMsg && (
                  <div className="py-6 text-center text-[12.5px]" style={{ color: "var(--ink-muted)" }}>
                    {autoScanJunk ? "本次未返回残留项。" : "本次未启用自动残留扫描。"}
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
                  ? `已处理 ${cleanResult.deleted} 项残留`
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
                disabled={!canStart}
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
                if (cancelRef.current) return;
                cancelRef.current = true;
                setCancelling(true);
                setErrorMsg(null);
                bridge.cancelUninstall().catch(err => {
                  cancelRef.current = false;
                  setCancelling(false);
                  if (inFlightRef.current) setErrorMsg("停止等待失败：" + (err instanceof Error ? err.message : String(err)));
                });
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
                disabled={cleaning}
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
    </Dialog>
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
        role="switch"
        aria-label={label}
        aria-checked={checked}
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
