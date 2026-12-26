import { useEffect, useMemo, useState } from "react";
import {
  AlertTriangle,
  Check,
  Copy,
  FolderOpen,
  Info,
  Layers,
  Play,
  Sparkles,
  Trash2,
  X,
  Zap,
} from "lucide-react";
import type { AppItem } from "../types";
import { formatSizeKb } from "../lib/themes";
import { bridge } from "../lib/bridge";
import { getBatchPlan, isCriticalApp, isOculus } from "../lib/safetyLogic";
import { AppIcon } from "./AppIcon";
import { useReviewPage } from "./useReviewPage";

interface DetailStageProps {
  focusedApp: AppItem | null;
  selectedApps: AppItem[];
  defaultSilent: boolean;
  defaultAutoJunk: boolean;
  actionsBlocked: boolean;
  onRemoveFromSelection: (id: string) => void;
  onClearSelection: () => void;
  onUninstall: (apps: AppItem[], silent: boolean) => void;
  onScanJunk: (apps: AppItem[]) => void;
  onToast: (msg: string) => void;
}

export function DetailStage({
  focusedApp,
  selectedApps,
  defaultSilent,
  defaultAutoJunk,
  actionsBlocked,
  onRemoveFromSelection,
  onClearSelection,
  onUninstall,
  onScanJunk,
  onToast,
}: DetailStageProps) {
  const [cert, setCert] = useState<{ certPublisher: string; certValid: boolean | null } | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  const isBatchMode = selectedApps.length >= 2;
  const queue = useReviewPage(selectedApps.length, "待处理队列");
  const targets = useMemo(() => selectedApps.length ? selectedApps : focusedApp ? [focusedApp] : [],
    [selectedApps, focusedApp]);
  const standard = useMemo(() => getBatchPlan(targets, false), [targets]);
  const primary = useMemo(() => defaultSilent ? getBatchPlan(targets, true) : standard,
    [targets, defaultSilent, standard]);
  const reason = primary.reason || standard.reason;
  const notice = reason && <p role="alert" className="text-[12px] break-words" style={{ color: "var(--warning)" }}>{reason}</p>;

  useEffect(() => {
    if (!focusedApp || isBatchMode) {
      setCert(null);
      return;
    }
    let alive = true;
    setCert(null);
    bridge
      .getAppCert(focusedApp.id)
      .then((res) => {
        if (alive && res) setCert(res);
      })
      .catch(() => {
        if (alive) onToast("读取证书主体失败");
      });
    return () => {
      alive = false;
    };
  }, [focusedApp, isBatchMode, onToast]);

  const copyText = async (key: string, label: string, val: string) => {
    if (!val) return;
    try {
      await bridge.copyText(val);
    } catch (err) {
      onToast("复制失败：" + (err instanceof Error ? err.message : String(err)));
      return;
    }
    setCopiedKey(key);
    onToast(`已复制${label}`);
    setTimeout(() => setCopiedKey((prev) => (prev === key ? null : prev)), 1400);
  };

  // Multi-select Batch Staging Studio (Zero Overlapping Floating Bars!)
  if (isBatchMode) {
    const orderedSelected = selectedApps;
    const totalKb = orderedSelected.reduce((acc, a) => acc + Math.max(0, a.sizeKb), 0);
    return (
      <aside
        className="w-[43%] min-w-[380px] max-w-[540px] shrink-0 flex flex-col h-full overflow-hidden"
        style={{
          backgroundColor: "var(--bg-stage)",
          backgroundImage: "var(--stage-glow)",
        }}
      >
        <div className="flex-1 overflow-y-auto px-8 py-7 flex flex-col justify-between gap-6">
          <div className="space-y-6">
            {/* Stacked App Avatars */}
            <div className="flex items-center justify-between">
              <div className="flex items-center -space-x-2">
                {orderedSelected.slice(0, 6).map((a) => (
                  <div
                    key={a.id}
                    className="rounded-xl p-1 border"
                    style={{
                      backgroundColor: "var(--bg-elevated)",
                      borderColor: "var(--hairline-strong)",
                    }}
                  >
                    <AppIcon src={a.iconUrl} name={a.name} size={34} />
                  </div>
                ))}
                {selectedApps.length > 6 && (
                  <div
                    className="w-10 h-10 rounded-xl border flex items-center justify-center text-[12px] font-medium tabular-nums"
                    style={{
                      backgroundColor: "var(--bg-elevated)",
                      borderColor: "var(--hairline-strong)",
                      color: "var(--ink-secondary)",
                    }}
                  >
                    +{selectedApps.length - 6}
                  </div>
                )}
              </div>

              <button
                type="button"
                onClick={onClearSelection}
                className="text-[12px] transition-opacity hover:opacity-80 cursor-pointer"
                style={{ color: "var(--ink-muted)" }}
              >
                清空选择
              </button>
            </div>

            {/* Editorial Readout */}
            <div>
              <div className="text-[12px] font-medium" style={{ color: "var(--ink-muted)" }}>
                批量卸载工作台 · 已选中 {selectedApps.length} 个应用
              </div>
              <div
                className="text-[34px] font-semibold tracking-[-0.03em] tabular-nums leading-tight mt-1"
                style={{ color: "var(--ink-primary)" }}
              >
                合计占用约 {formatSizeKb(totalKb)}
              </div>
              <p className="text-[12.5px] mt-1.5 leading-relaxed" style={{ color: "var(--ink-secondary)" }}>
                逐项执行确认页中的卸载计划。{defaultAutoJunk ? "卸载后将扫描残留，清理前请逐项复核。" : "卸载后默认不扫描残留。"}
              </p>
            </div>

            {/* Primary Batch Action Stack */}
            <div className="space-y-2.5">
              {notice}
              {selectedApps.some(isCriticalApp) && (
                <p role="alert" className="text-[12px]" style={{ color: "var(--warning)" }}>
                  高危组件须单独确认。请先将其移出队列，否则宿主会拒绝整批卸载。
                </p>
              )}
              <button
                type="button"
                disabled={actionsBlocked || !!primary.reason}
                onClick={() => onUninstall(selectedApps, primary.effectiveSilent)}
                className="w-full h-11 rounded-xl font-medium text-[13.5px] flex items-center justify-center gap-2 transition-opacity hover:opacity-92 cursor-pointer"
                style={{
                  backgroundColor: "var(--danger)",
                  color: "#ffffff",
                }}
              >
                <Zap className="w-4 h-4" />
                <span>
                  查看批量卸载计划 ({selectedApps.length})
                </span>
              </button>
              <div className="grid grid-cols-2 gap-2.5">
                <button
                  type="button"
                  disabled={actionsBlocked || !!standard.reason}
                  onClick={() => onUninstall(selectedApps, false)}
                  className="h-9.5 rounded-xl border text-[12.5px] font-medium flex items-center justify-center gap-1.5 transition-colors cursor-pointer"
                  style={{
                    backgroundColor: "var(--bg-control)",
                    borderColor: "var(--hairline)",
                    color: "var(--ink-primary)",
                  }}
                >
                  <Play className="w-3.5 h-3.5" />
                  <span>标准逐个卸载</span>
                </button>
                <button
                  type="button"
                  disabled={actionsBlocked}
                  onClick={() => onScanJunk(selectedApps)}
                  className="h-9.5 rounded-xl border text-[12.5px] font-medium flex items-center justify-center gap-1.5 transition-colors cursor-pointer"
                  style={{
                    backgroundColor: "var(--bg-control)",
                    borderColor: "var(--hairline)",
                    color: "var(--ink-primary)",
                  }}
                >
                  <Sparkles className="w-3.5 h-3.5" />
                  <span>仅批量扫残留</span>
                </button>
              </div>
            </div>

            {/* Selected Queue */}
            <div className="pt-2 border-t" style={{ borderColor: "var(--hairline)" }}>
              <div className="text-[11.5px] font-medium mb-2" style={{ color: "var(--ink-muted)" }}>
                待处理队列
              </div>
              {queue.controls}
              <div key={queue.start} className="divide-y" style={{ borderColor: "var(--hairline)" }}>
                {orderedSelected.slice(queue.start, queue.end).map((a) => (
                  <div
                    key={a.id}
                    className="py-2.5 flex items-center gap-3"
                    style={{ borderColor: "var(--hairline)" }}
                  >
                    <AppIcon src={a.iconUrl} name={a.name} size={26} />
                    <div className="min-w-0 flex-1">
                      <div className="text-[13px] font-medium truncate" style={{ color: "var(--ink-primary)" }}>
                        {a.name}
                      </div>
                    </div>
                    <span className="text-[12px] tabular-nums shrink-0" style={{ color: "var(--ink-secondary)" }}>
                      {formatSizeKb(a.sizeKb)}
                    </span>
                    <button
                      type="button"
                      onClick={() => onRemoveFromSelection(a.id)}
                      className="p-1 rounded hover:opacity-80 cursor-pointer"
                      style={{ color: "var(--ink-muted)" }}
                      title="移出队列"
                      aria-label={`移出队列 ${a.name}`}
                    >
                      <X className="w-3.5 h-3.5" />
                    </button>
                  </div>
                ))}
              </div>
            </div>
          </div>

          <div
            className="pt-4 border-t flex items-center gap-2 text-[11.5px]"
            style={{ borderColor: "var(--hairline)", color: "var(--ink-muted)" }}
          >
            <Info className="w-3.5 h-3.5 shrink-0" aria-hidden="true" />
            <span>各应用的备份范围见执行计划，备份无法替代重新安装。</span>
          </div>
        </div>
      </aside>
    );
  }

  // Empty Fallback (while initial scan boots)
  if (!focusedApp) {
    return (
      <aside
        className="w-[43%] min-w-[380px] max-w-[540px] shrink-0 flex flex-col items-center justify-center px-8 text-center"
        style={{
          backgroundColor: "var(--bg-stage)",
          backgroundImage: "var(--stage-glow)",
        }}
      >
        <Layers className="w-8 h-8 mb-3 opacity-30" style={{ color: "var(--ink-muted)" }} />
        <div className="text-[14px] font-medium" style={{ color: "var(--ink-secondary)" }}>
          选择左侧任意应用查看详情
        </div>
        <div className="text-[12px] mt-1" style={{ color: "var(--ink-muted)" }}>
          勾选多个应用可进入批量极速卸载工作台
        </div>
      </aside>
    );
  }

  const command = primary.reason ? "" : primary.entries[0].plan?.command ?? "";
  const critical = isCriticalApp(focusedApp);
  return (
    <aside
      className="w-[43%] min-w-[380px] max-w-[540px] shrink-0 flex flex-col h-full overflow-hidden"
      style={{
        backgroundColor: "var(--bg-stage)",
        backgroundImage: "var(--stage-glow)",
      }}
    >
      <div className="flex-1 overflow-y-auto px-8 py-7 flex flex-col justify-between gap-7">
        <div className="space-y-7">
          {/* App Hero */}
          <div className="flex items-start gap-4">
            <AppIcon src={focusedApp.iconUrl} name={focusedApp.name} size={64} elevated />
            <div className="min-w-0 flex-1 pt-0.5">
              <h2
                className="text-[20px] font-semibold tracking-[-0.02em] leading-snug break-words"
                style={{ color: "var(--ink-primary)" }}
              >
                {focusedApp.name}
              </h2>
              <div
                className="text-[12.5px] mt-1 flex items-center gap-1.5 flex-wrap"
                style={{ color: "var(--ink-secondary)" }}
              >
                <span>{focusedApp.publisher || "未知发布商"}</span>
                {focusedApp.version && (
                  <>
                    <span className="opacity-40">·</span>
                    <span className="tabular-nums">{focusedApp.version}</span>
                  </>
                )}
              </div>
              {/* Even older hosts reporting a valid certificate chain did not verify the file signature. */}
              {cert?.certPublisher?.trim() && (
                <div
                  className="text-[11.5px] break-words mt-2"
                  style={{ color: "var(--ink-muted)" }}
                >
                  <span>证书主体（未核验文件签名） · {cert.certPublisher}</span>
                  {cert.certValid === false && <p style={{ color: "var(--danger)" }}>证书链校验未通过</p>}
                </div>
              )}
            </div>
          </div>

          {/* Clean Hairline 3-Stat Strip (Zero Heavy Boxed Cards) */}
          <div
            className="grid grid-cols-3 py-4 border-y"
            style={{ borderColor: "var(--hairline)" }}
          >
            <div className="pr-3">
              <div className="text-[11px]" style={{ color: "var(--ink-muted)" }}>
                占用空间
              </div>
              <div
                className="text-[16px] font-semibold tabular-nums mt-0.5"
                style={{ color: "var(--ink-primary)" }}
              >
                {formatSizeKb(focusedApp.sizeKb)}
              </div>
            </div>
            <div className="px-4 border-l" style={{ borderColor: "var(--hairline)" }}>
              <div className="text-[11px]" style={{ color: "var(--ink-muted)" }}>
                安装日期
              </div>
              <div
                className="text-[15px] font-medium tabular-nums mt-0.5"
                style={{ color: "var(--ink-primary)" }}
              >
                {focusedApp.installDate || "未记录"}
              </div>
            </div>
            <div className="pl-4 border-l" style={{ borderColor: "var(--hairline)" }}>
              <div className="text-[11px]" style={{ color: "var(--ink-muted)" }}>
                安装封装
              </div>
              <div
                className="text-[14px] font-medium mt-0.5 truncate"
                style={{ color: "var(--ink-primary)" }}
              >
                {focusedApp.uninstallerKind}
                {focusedApp.architecture !== "未知" ? ` · ${focusedApp.architecture}` : ""}
              </div>
            </div>
          </div>

          {/* Risk Notice for Hardware Drivers / Core System / Shared Runtimes */}
          {!isOculus(focusedApp) && (critical || focusedApp.riskLevel === "caution") && (
            <div
              className="rounded-xl border px-3.5 py-2.5 flex items-start gap-2.5 text-[12px] leading-relaxed"
              style={{
                backgroundColor:
                  critical ? "var(--danger-soft)" : "var(--warning-soft)",
                borderColor:
                  critical
                    ? "color-mix(in srgb, var(--danger) 35%, transparent)"
                    : "color-mix(in srgb, var(--warning) 35%, transparent)",
                color: critical ? "var(--danger)" : "var(--warning)",
              }}
            >
              <AlertTriangle className="w-4 h-4 shrink-0 mt-0.5" />
              <span>{focusedApp.riskReason || (critical ? "受保护组件，请谨慎卸载" : "请谨慎卸载")}</span>
            </div>
          )}

          {/* Confident Action Row */}
          <div className="space-y-2.5">
            {notice}
            <button
              type="button"
              disabled={actionsBlocked || !!primary.reason}
              onClick={() => onUninstall([focusedApp], primary.effectiveSilent)}
              className="w-full h-10.5 rounded-xl font-medium text-[13.5px] flex items-center justify-center gap-2 transition-opacity hover:opacity-92 cursor-pointer"
              style={{
                backgroundColor: "var(--danger)",
                color: "#ffffff",
              }}
            >
              {primary.effectiveSilent && focusedApp.quietPossible ? <Zap className="w-4 h-4" /> : <Trash2 className="w-4 h-4" />}
              <span>{critical ? "查看高危组件卸载计划" : "查看卸载计划"}{defaultAutoJunk ? " · 卸载后扫描残留" : ""}</span>
            </button>

            <div className="grid grid-cols-2 gap-2.5">
              <button
                type="button"
                disabled={actionsBlocked || !!standard.reason}
                onClick={() => onUninstall([focusedApp], false)}
                className="h-9.5 rounded-xl border text-[12.5px] font-medium flex items-center justify-center gap-1.5 transition-colors cursor-pointer"
                style={{
                  backgroundColor: "var(--bg-control)",
                  borderColor: "var(--hairline)",
                  color: "var(--ink-primary)",
                }}
              >
                <Play className="w-3.5 h-3.5" />
                <span>标准卸载</span>
              </button>
              <button
                type="button"
                disabled={actionsBlocked}
                onClick={() => onScanJunk([focusedApp])}
                className="h-9.5 rounded-xl border text-[12.5px] font-medium flex items-center justify-center gap-1.5 transition-colors cursor-pointer"
                style={{
                  backgroundColor: "var(--bg-control)",
                  borderColor: "var(--hairline)",
                  color: "var(--ink-primary)",
                }}
              >
                <Sparkles className="w-3.5 h-3.5" />
                <span>仅深度扫残留</span>
              </button>
            </div>
          </div>

          {/* Quiet Key-Value Spec Rows (Borderless Hairlines) */}
          <div className="divide-y" style={{ borderColor: "var(--hairline)" }}>
            <SpecRow
              label="安装位置"
              value={focusedApp.installLocation || "未登记"}
              canCopy={Boolean(focusedApp.installLocation)}
              copied={copiedKey === "loc"}
              onCopy={() => copyText("loc", "安装位置", focusedApp.installLocation)}
              extraIcon={focusedApp.installLocation ? FolderOpen : undefined}
              extraTitle="在资源管理器中定位"
              onExtra={() =>
                bridge
                  .revealPath(focusedApp.installLocation)
                  .catch((err) => onToast("定位目录失败：" + (err instanceof Error ? err.message : String(err))))
              }
            />
            <SpecRow
              label="注册表项"
              value={focusedApp.registryPath || "无（应用商店 / 便携条目）"}
              canCopy={Boolean(focusedApp.registryPath)}
              copied={copiedKey === "reg"}
              onCopy={() => copyText("reg", "注册表路径", focusedApp.registryPath)}
              mono
            />
            <SpecRow
              label="默认计划指令"
              value={command || "无可用计划"}
              canCopy={Boolean(command)}
              copied={copiedKey === "cmd"}
              onCopy={() => copyText("cmd", "卸载指令", command)}
              mono
            />
            <SpecRow
              label="安装范围"
              value={
                (focusedApp.scope === "user" ? "当前用户" : "所有用户（系统级）") +
                (focusedApp.hasStartups ? " · 检测到关联开机自启" : "") +
                (focusedApp.isProtected ? " · 系统标记保护" : "")
              }
            />
          </div>
        </div>

        {/* Quiet Safety Footer */}
        <div
          className="pt-4 border-t flex items-center gap-2 text-[11.5px]"
          style={{ borderColor: "var(--hairline)", color: "var(--ink-muted)" }}
        >
          <Info className="w-3.5 h-3.5 shrink-0" aria-hidden="true" />
          <span>备份范围见确认页，备份不能恢复完整应用。清理残留后请检查恢复记录。</span>
        </div>
      </div>
    </aside>
  );
}

function SpecRow({
  label,
  value,
  mono,
  canCopy,
  copied,
  onCopy,
  extraIcon: ExtraIcon,
  extraTitle,
  onExtra,
}: {
  label: string;
  value: string;
  mono?: boolean;
  canCopy?: boolean;
  copied?: boolean;
  onCopy?: () => void;
  extraIcon?: React.ComponentType<{ className?: string }>;
  extraTitle?: string;
  onExtra?: () => void;
}) {
  return (
    <div className="py-3 space-y-1" style={{ borderColor: "var(--hairline)" }}>
      <div className="flex items-center justify-between gap-2">
        <span className="text-[11px] font-medium" style={{ color: "var(--ink-muted)" }}>
          {label}
        </span>
        {(canCopy || ExtraIcon) && (
          <div className="flex items-center gap-1">
            {ExtraIcon && onExtra && (
              <button
                type="button"
                onClick={onExtra}
                className="p-1 rounded hover:opacity-80 cursor-pointer"
                style={{ color: "var(--ink-secondary)" }}
                title={extraTitle}
              >
                <ExtraIcon className="w-3.5 h-3.5" />
              </button>
            )}
            {canCopy && onCopy && (
              <button
                type="button"
                onClick={onCopy}
                className="p-1 rounded hover:opacity-80 cursor-pointer"
                style={{ color: copied ? "var(--success)" : "var(--ink-muted)" }}
                title={`复制${label}`}
              >
                {copied ? <Check className="w-3.5 h-3.5" /> : <Copy className="w-3.5 h-3.5" />}
              </button>
            )}
          </div>
        )}
      </div>
      <div
        className={`text-[12px] break-all select-text leading-relaxed ${mono ? "mono text-[11.5px]" : ""}`}
        style={{ color: "var(--ink-secondary)" }}
      >
        {value}
      </div>
    </div>
  );
}
