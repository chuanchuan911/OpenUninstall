import { Check, FolderOpen, ShieldCheck } from "lucide-react";
import type { AppSettings, SystemStatus, ThemeId } from "../types";
import { THEMES } from "../lib/themes";
import { bridge } from "../lib/bridge";

interface SettingsViewProps {
  settings: AppSettings;
  status: SystemStatus | null;
  onUpdateSettings: (patch: Partial<AppSettings>) => void;
  onSelectTheme: (t: ThemeId) => void;
  onToast: (msg: string) => void;
}

export function SettingsView({
  settings,
  status,
  onUpdateSettings,
  onSelectTheme,
  onToast,
}: SettingsViewProps) {
  return (
    <div
      className="flex-1 overflow-y-auto h-full"
      style={{ backgroundColor: "var(--bg-base)" }}
    >
      <div className="max-w-[860px] mx-auto px-8 py-8 space-y-9">
        <div>
          <h1
            className="text-[22px] font-semibold tracking-[-0.02em]"
            style={{ color: "var(--ink-primary)" }}
          >
            外观与安全设置
          </h1>
          <p className="text-[12.5px] mt-1" style={{ color: "var(--ink-muted)" }}>
            自定义配色主题、静默卸载偏好并管理 OpenUninstall v2 双引擎数据目录
          </p>
        </div>

        {/* 4 Curated Visual Theme Cards */}
        <section className="space-y-3.5">
          <div className="text-[13px] font-medium" style={{ color: "var(--ink-secondary)" }}>
            配色主题
          </div>
          <div className="grid grid-cols-2 lg:grid-cols-4 gap-3.5">
            {THEMES.map((t) => {
              const active = settings.theme === t.id;
              return (
                <button
                  key={t.id}
                  aria-pressed={active}
                  type="button"
                  onClick={() => onSelectTheme(t.id)}
                  className="rounded-2xl border p-3 text-left transition-all cursor-pointer flex flex-col gap-3"
                  style={{
                    backgroundColor: active ? "var(--bg-stage)" : "transparent",
                    borderColor: active ? "var(--accent)" : "var(--hairline)",
                  }}
                >
                  {/* Minimalist Split-View Live Preview */}
                  <div
                    className="h-24 rounded-xl border overflow-hidden flex flex-col"
                    style={{
                      backgroundColor: t.swatches.canvas,
                      borderColor: t.isDark ? "rgba(255,255,255,0.08)" : "rgba(24,24,27,0.1)",
                    }}
                  >
                    <div
                      className="h-4.5 px-2 flex items-center justify-between border-b"
                      style={{ borderColor: t.isDark ? "rgba(255,255,255,0.06)" : "rgba(24,24,27,0.08)" }}
                    >
                      <span className="w-2 h-2 rounded-sm" style={{ backgroundColor: t.swatches.accent }} />
                      <div
                        className="w-14 h-2 rounded-full opacity-25"
                        style={{ backgroundColor: t.swatches.ink }}
                      />
                      <span className="w-2 h-1 rounded-full opacity-30" style={{ backgroundColor: t.swatches.ink }} />
                    </div>
                    <div className="flex-1 flex">
                      <div
                        className="w-[56%] p-2 space-y-1.5 border-r"
                        style={{ borderColor: t.isDark ? "rgba(255,255,255,0.06)" : "rgba(24,24,27,0.08)" }}
                      >
                        <div className="h-2 w-4/5 rounded-full opacity-70" style={{ backgroundColor: t.swatches.ink }} />
                        <div className="h-1.5 w-3/5 rounded-full opacity-25" style={{ backgroundColor: t.swatches.ink }} />
                        <div className="h-1.5 w-2/3 rounded-full opacity-25" style={{ backgroundColor: t.swatches.ink }} />
                      </div>
                      <div
                        className="flex-1 p-2 flex flex-col justify-between"
                        style={{ backgroundColor: t.swatches.stage }}
                      >
                        <div className="flex items-center gap-1.5">
                          <span className="w-3.5 h-3.5 rounded-md opacity-85" style={{ backgroundColor: t.swatches.accent }} />
                          <span className="h-1.5 flex-1 rounded-full opacity-60" style={{ backgroundColor: t.swatches.ink }} />
                        </div>
                        <div className="h-3 rounded-md" style={{ backgroundColor: t.swatches.danger }} />
                      </div>
                    </div>
                  </div>

                  <div className="space-y-0.5">
                    <div className="flex items-center justify-between gap-1.5">
                      <span className="font-semibold text-[13px]" style={{ color: "var(--ink-primary)" }}>
                        {t.name}
                      </span>
                      {active && (
                        <span
                          className="w-4.5 h-4.5 rounded-full flex items-center justify-center shrink-0"
                          style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
                        >
                          <Check className="w-2.5 h-2.5 stroke-[3]" />
                        </span>
                      )}
                    </div>
                    <div className="text-[11px] leading-snug" style={{ color: "var(--ink-muted)" }}>
                      {t.subtitle}
                    </div>
                  </div>
                </button>
              );
            })}
          </div>
        </section>

        {/* Clean Hairline Preferences */}
        <section className="space-y-2">
          <div className="text-[13px] font-medium" style={{ color: "var(--ink-secondary)" }}>
            卸载与扫描偏好
          </div>
          <div className="divide-y border-y" style={{ borderColor: "var(--hairline)" }}>
            <SettingToggle
              title="默认使用极速静默卸载"
              desc="优先请求静默模式。实际方式由宿主计划决定，高危组件强制关闭静默。"
              checked={settings.defaultSilent}
              onChange={(v) => onUpdateSettings({ defaultSilent: v })}
            />
            <SettingToggle
              title="卸载完成后自动深度扫残留"
              desc="对满足条件的项目扫描残留，清理前仍需复核并确认。"
              checked={settings.autoScanJunk}
              onChange={(v) => onUpdateSettings({ autoScanJunk: v })}
            />
            <SettingToggle
              title="扫描未注册的便携软件"
              desc="额外扫描 Program Files 等目录中未登记注册表的便携软件（会略微增加扫描耗时）"
              checked={settings.scanDrives}
              onChange={(v) => onUpdateSettings({ scanDrives: v })}
            />
          </div>
        </section>

        {/* Quiet Architecture & Directories */}
        <section className="space-y-3">
          <div className="flex items-center gap-2 text-[13px] font-medium" style={{ color: "var(--ink-secondary)" }}>
            <ShieldCheck className="w-4 h-4" style={{ color: "var(--success)" }} />
            <span>引擎与安全目录</span>
          </div>
          <div className="divide-y border-y text-[12.5px]" style={{ borderColor: "var(--hairline)" }}>
            <div className="py-3 flex items-center justify-between gap-4" style={{ borderColor: "var(--hairline)" }}>
              <span style={{ color: "var(--ink-muted)" }}>双引擎版本</span>
              <span style={{ color: "var(--ink-primary)" }}>
                {status ? `OpenUninstall v${status.appVersion} · Bulk Crap Uninstaller ${status.bcuEngineVersion}` : "尚未获取桌面宿主信息"}
              </span>
            </div>
            <div className="py-3 flex items-center justify-between gap-4" style={{ borderColor: "var(--hairline)" }}>
              <span style={{ color: "var(--ink-muted)" }}>四重安全护栏</span>
              <span style={{ color: "var(--ink-secondary)" }}>
                路径检查 · 联接点检查 · 按计划备份注册表 · 按批次记录清理结果
              </span>
            </div>
            {status && (
              <>
                <DirRow label="可恢复回收站" path={status.trashDir} onToast={onToast} />
                <DirRow label="注册表备份目录" path={status.backupDir} onToast={onToast} />
                {status.logsDir && <DirRow label="操作审计日志" path={status.logsDir} onToast={onToast} />}
              </>
            )}
          </div>
        </section>
      </div>
    </div>
  );
}

function SettingToggle({
  title,
  desc,
  checked,
  onChange,
}: {
  title: string;
  desc: string;
  checked: boolean;
  onChange: (val: boolean) => void;
}) {
  return (
    <div className="py-3.5 flex items-center justify-between gap-4" style={{ borderColor: "var(--hairline)" }}>
      <div>
        <div className="text-[13.5px] font-medium" style={{ color: "var(--ink-primary)" }}>
          {title}
        </div>
        <div className="text-[11.5px] mt-0.5" style={{ color: "var(--ink-muted)" }}>
          {desc}
        </div>
      </div>
      <button
        type="button"
        role="switch"
        aria-label={title}
        aria-checked={checked}
        onClick={() => onChange(!checked)}
        className="w-10 h-5.5 rounded-full p-0.5 transition-colors cursor-pointer shrink-0 flex items-center"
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

function DirRow({ label, path, onToast }: { label: string; path: string; onToast: (msg: string) => void }) {
  return (
    <div className="py-3 flex items-center justify-between gap-4" style={{ borderColor: "var(--hairline)" }}>
      <span className="shrink-0 w-28" style={{ color: "var(--ink-muted)" }}>
        {label}
      </span>
      <span className="flex-1 min-w-0 mono text-[11.5px] break-all select-text" style={{ color: "var(--ink-secondary)" }}>
        {path}
      </span>
      <button
        type="button"
        aria-label={`打开${label}`}
        onClick={() =>
          bridge
            .openFolder(path)
            .catch((err) => onToast(`打开${label}失败：` + (err instanceof Error ? err.message : String(err))))
        }
        className="h-7 px-2.5 rounded-lg border text-[11.5px] flex items-center gap-1 cursor-pointer shrink-0"
        style={{
          backgroundColor: "var(--bg-control)",
          borderColor: "var(--hairline)",
          color: "var(--ink-primary)",
        }}
      >
        <FolderOpen className="w-3 h-3" />
        <span>打开</span>
      </button>
    </div>
  );
}
