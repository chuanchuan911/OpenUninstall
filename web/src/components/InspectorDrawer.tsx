import { useEffect, useState } from "react";
import {
  Check,
  Copy,
  FolderOpen,
  Play,
  ShieldCheck,
  ShieldQuestion,
  Sparkles,
  Terminal,
  X,
  Zap,
} from "lucide-react";
import type { AppItem } from "../types";
import { formatSizeKb } from "../lib/themes";
import { bridge } from "../lib/bridge";
import { AppIcon } from "./AppIcon";

interface InspectorDrawerProps {
  app: AppItem | null;
  onClose: () => void;
  onUninstall: (app: AppItem, silent: boolean) => void;
  onScanJunk: (app: AppItem) => void;
  onToast: (msg: string) => void;
}

export function InspectorDrawer({
  app,
  onClose,
  onUninstall,
  onScanJunk,
  onToast,
}: InspectorDrawerProps) {
  const [cert, setCert] = useState<{ certPublisher: string; certValid: boolean | null } | null>(null);
  const [loadingCert, setLoadingCert] = useState(false);
  const [copiedField, setCopiedField] = useState<string | null>(null);

  useEffect(() => {
    if (!app) {
      setCert(null);
      return;
    }
    let alive = true;
    setCert(null);
    setLoadingCert(true);
    bridge
      .getAppCert(app.id)
      .then((res) => {
        if (alive && res) setCert(res);
      })
      .catch(() => {})
      .finally(() => {
        if (alive) setLoadingCert(false);
      });
    return () => {
      alive = false;
    };
  }, [app?.id]);

  if (!app) return null;

  const copyField = async (label: string, val: string) => {
    if (!val) return;
    await bridge.copyText(val);
    setCopiedField(label);
    onToast(`已复制${label}`);
    setTimeout(() => setCopiedField((prev) => (prev === label ? null : prev)), 1500);
  };

  return (
    <aside
      className="w-[332px] shrink-0 border-l flex flex-col h-full overflow-hidden"
      style={{
        backgroundColor: "var(--bg-sidebar)",
        borderColor: "var(--border-subtle)",
      }}
    >
      {/* Header */}
      <div
        className="px-4 py-3 border-b flex items-center justify-between shrink-0"
        style={{ borderColor: "var(--border-subtle)" }}
      >
        <span className="text-[12px] font-semibold" style={{ color: "var(--text-secondary)" }}>
          程序详情检查器
        </span>
        <button
          type="button"
          onClick={onClose}
          className="w-7 h-7 rounded-lg flex items-center justify-center cursor-pointer hover:opacity-80"
          style={{ color: "var(--text-muted)" }}
          title="收起详情面板"
        >
          <X className="w-4 h-4" />
        </button>
      </div>

      {/* Scrollable Body */}
      <div className="flex-1 overflow-y-auto p-4 space-y-4">
        {/* Identity */}
        <div className="flex items-start gap-3">
          <AppIcon src={app.iconUrl} name={app.name} size={48} />
          <div className="min-w-0 flex-1">
            <h2
              className="font-semibold text-[15px] leading-snug break-words"
              style={{ color: "var(--text-primary)" }}
            >
              {app.name}
            </h2>
            <div className="text-[12px] mt-0.5 truncate" style={{ color: "var(--text-secondary)" }}>
              {app.publisher || "未知发布商"}
            </div>
            <div className="flex items-center gap-1.5 flex-wrap mt-2">
              <Tag label={app.uninstallerKind} tone="accent" />
              <Tag label={app.architecture} />
              <Tag label={app.scope === "user" ? "当前用户" : "所有用户"} />
              {app.version && <Tag label={`v${app.version}`} />}
            </div>
          </div>
        </div>

        {/* Metrics Grid */}
        <div className="grid grid-cols-2 gap-2">
          <div
            className="rounded-xl border p-2.5"
            style={{
              backgroundColor: "var(--bg-surface)",
              borderColor: "var(--border-subtle)",
            }}
          >
            <div className="text-[11px]" style={{ color: "var(--text-muted)" }}>
              估算体积
            </div>
            <div className="text-[14px] font-semibold tabular-nums mt-0.5" style={{ color: "var(--text-primary)" }}>
              {formatSizeKb(app.sizeKb)}
            </div>
          </div>
          <div
            className="rounded-xl border p-2.5"
            style={{
              backgroundColor: "var(--bg-surface)",
              borderColor: "var(--border-subtle)",
            }}
          >
            <div className="text-[11px]" style={{ color: "var(--text-muted)" }}>
              安装日期
            </div>
            <div className="text-[14px] font-semibold tabular-nums mt-0.5" style={{ color: "var(--text-primary)" }}>
              {app.installDate || "未记录"}
            </div>
          </div>
        </div>

        {/* Certificate Status (On-Demand) */}
        <div
          className="rounded-xl border px-3 py-2 flex items-center gap-2 text-[12px]"
          style={{
            backgroundColor: "var(--bg-surface)",
            borderColor: "var(--border-subtle)",
          }}
        >
          {loadingCert ? (
            <span style={{ color: "var(--text-muted)" }}>正在按需校验数字签名…</span>
          ) : cert?.certPublisher ? (
            <>
              <ShieldCheck
                className="w-4 h-4 shrink-0"
                style={{ color: cert.certValid === false ? "var(--warning)" : "var(--success)" }}
              />
              <span className="truncate" style={{ color: "var(--text-primary)" }}>
                签名：{cert.certPublisher}
              </span>
            </>
          ) : (
            <>
              <ShieldQuestion className="w-4 h-4 shrink-0" style={{ color: "var(--text-muted)" }} />
              <span style={{ color: "var(--text-muted)" }}>未检测到可提取的 Authenticode 签名</span>
            </>
          )}
        </div>

        {/* Primary Action Stack */}
        <div className="space-y-2">
          <button
            type="button"
            onClick={() => onUninstall(app, true)}
            className="w-full h-9 rounded-xl font-medium text-[13px] flex items-center justify-center gap-1.5 transition-opacity hover:opacity-90 cursor-pointer"
            style={{ backgroundColor: "var(--danger)", color: "#ffffff" }}
          >
            <Zap className="w-4 h-4" />
            <span>{app.quietPossible ? "极速静默卸载 + 自动清残留" : "卸载并自动深度扫残留"}</span>
          </button>
          <div className="grid grid-cols-2 gap-2">
            <button
              type="button"
              onClick={() => onUninstall(app, false)}
              className="h-8.5 rounded-xl border font-medium text-[12px] flex items-center justify-center gap-1.5 transition-colors cursor-pointer"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-primary)",
              }}
            >
              <Play className="w-3.5 h-3.5" />
              <span>标准卸载</span>
            </button>
            <button
              type="button"
              onClick={() => onScanJunk(app)}
              className="h-8.5 rounded-xl border font-medium text-[12px] flex items-center justify-center gap-1.5 transition-colors cursor-pointer"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-primary)",
              }}
            >
              <Sparkles className="w-3.5 h-3.5" />
              <span>深度扫残留</span>
            </button>
          </div>
        </div>

        {/* Technical Metadata */}
        <div className="space-y-3 pt-2 border-t" style={{ borderColor: "var(--border-subtle)" }}>
          <MetaBlock
            label="安装目录"
            value={app.installLocation}
            copied={copiedField === "安装目录"}
            onCopy={() => copyField("安装目录", app.installLocation)}
            extraAction={
              app.installLocation
                ? {
                    title: "在资源管理器中定位",
                    icon: FolderOpen,
                    onClick: () => bridge.revealPath(app.installLocation),
                  }
                : undefined
            }
          />
          <MetaBlock
            label="注册表项"
            value={app.registryPath}
            copied={copiedField === "注册表路径"}
            onCopy={() => copyField("注册表路径", app.registryPath)}
          />
          <MetaBlock
            label="静默卸载命令"
            value={app.quietUninstallString || app.uninstallString}
            copied={copiedField === "卸载命令"}
            onCopy={() => copyField("卸载命令", app.quietUninstallString || app.uninstallString)}
            isCode
          />
        </div>
      </div>
    </aside>
  );
}

function Tag({ label, tone = "neutral" }: { label: string; tone?: "neutral" | "accent" }) {
  return (
    <span
      className="text-[11px] px-2 py-0.5 rounded-md font-medium"
      style={{
        backgroundColor: tone === "accent" ? "var(--accent-soft)" : "var(--bg-surface)",
        color: tone === "accent" ? "var(--accent)" : "var(--text-secondary)",
      }}
    >
      {label}
    </span>
  );
}

function MetaBlock({
  label,
  value,
  copied,
  onCopy,
  extraAction,
  isCode,
}: {
  label: string;
  value: string;
  copied: boolean;
  onCopy: () => void;
  extraAction?: { title: string; icon: React.ComponentType<{ className?: string }>; onClick: () => void };
  isCode?: boolean;
}) {
  const ExtraIcon = extraAction?.icon;
  return (
    <div className="space-y-1">
      <div className="flex items-center justify-between">
        <span className="text-[11px] font-medium flex items-center gap-1" style={{ color: "var(--text-muted)" }}>
          {isCode && <Terminal className="w-3 h-3" />}
          {label}
        </span>
        {value && (
          <div className="flex items-center gap-1">
            {extraAction && ExtraIcon && (
              <button
                type="button"
                onClick={extraAction.onClick}
                className="p-1 rounded hover:opacity-80 cursor-pointer"
                style={{ color: "var(--accent)" }}
                title={extraAction.title}
              >
                <ExtraIcon className="w-3.5 h-3.5" />
              </button>
            )}
            <button
              type="button"
              onClick={onCopy}
              className="p-1 rounded hover:opacity-80 cursor-pointer"
              style={{ color: copied ? "var(--success)" : "var(--text-muted)" }}
              title={`复制${label}`}
            >
              {copied ? <Check className="w-3.5 h-3.5" /> : <Copy className="w-3.5 h-3.5" />}
            </button>
          </div>
        )}
      </div>
      <div
        className={`rounded-lg border px-2.5 py-2 text-[11.5px] break-all select-text ${isCode ? "mono" : ""}`}
        style={{
          backgroundColor: "var(--bg-input)",
          borderColor: "var(--border-subtle)",
          color: value ? "var(--text-secondary)" : "var(--text-muted)",
        }}
      >
        {value || "无"}
      </div>
    </div>
  );
}
