import {
  Check,
  Cpu,
  FolderOpen,
  HardDrive,
  Palette,
  ShieldCheck,
  Sparkles,
  Zap,
} from "lucide-react";
import type { AppSettings, SystemStatus, ThemeId } from "../types";
import { THEMES } from "../lib/themes";
import { bridge } from "../lib/bridge";

interface SettingsViewProps {
  settings: AppSettings;
  status: SystemStatus | null;
  onUpdateSettings: (patch: Partial<AppSettings>) => void;
  onSelectTheme: (t: ThemeId) => void;
}

export function SettingsView({
  settings,
  status,
  onUpdateSettings,
  onSelectTheme,
}: SettingsViewProps) {
  return (
    <div className="flex-1 flex flex-col min-w-0 h-full overflow-hidden">
      <div
        className="px-5 pt-4 pb-4 border-b shrink-0"
        style={{
          backgroundColor: "var(--bg-canvas)",
          borderColor: "var(--border-subtle)",
        }}
      >
        <h1 className="text-[17px] font-semibold tracking-tight" style={{ color: "var(--text-primary)" }}>
          设置与安全架构
        </h1>
        <p className="text-[12px] mt-0.5" style={{ color: "var(--text-muted)" }}>
          自由切换多套现代配色主题、配置高速静默卸载行为并查看 OpenUninstall v2 + BCUninstaller 双引擎安全护栏
        </p>
      </div>

      <div className="flex-1 overflow-y-auto p-5 space-y-6 max-w-[960px]">
        {/* Theme Gallery */}
        <section className="space-y-3">
          <div className="flex items-center gap-2">
            <Palette className="w-4 h-4" style={{ color: "var(--accent)" }} />
            <h2 className="text-[14px] font-semibold" style={{ color: "var(--text-primary)" }}>
              界面主题与配色方案
            </h2>
            <span className="text-[11.5px]" style={{ color: "var(--text-muted)" }}>
              即时生效，并自动同步 Windows 11 原生窗口暗色/浅色标题栏边框
            </span>
          </div>

          <div className="grid grid-cols-2 lg:grid-cols-4 gap-3">
            {THEMES.map((t) => {
              const active = settings.theme === t.id;
              return (
                <button
                  key={t.id}
                  type="button"
                  onClick={() => onSelectTheme(t.id)}
                  className="rounded-2xl border p-3 text-left transition-all cursor-pointer flex flex-col gap-3"
                  style={{
                    backgroundColor: active ? "var(--accent-soft)" : "var(--bg-surface)",
                    borderColor: active ? "var(--accent)" : "var(--border-main)",
                  }}
                >
                  {/* Live Mini-UI Preview */}
                  <div
                    className="h-22 rounded-xl border overflow-hidden flex flex-col"
                    style={{
                      backgroundColor: t.swatches.canvas,
                      borderColor: t.isDark ? "rgba(255,255,255,0.08)" : "rgba(15,23,42,0.10)",
                    }}
                  >
                    <div
                      className="h-4 px-2 flex items-center justify-between border-b"
                      style={{
                        backgroundColor: t.swatches.sidebar,
                        borderColor: t.isDark ? "rgba(255,255,255,0.06)" : "rgba(15,23,42,0.08)",
                      }}
                    >
                      <div className="flex items-center gap-1">
                        <span className="w-2 h-2 rounded-sm" style={{ backgroundColor: t.swatches.accent }} />
                        <span
                          className="w-8 h-1 rounded-full opacity-60"
                          style={{ backgroundColor: t.swatches.text }}
                        />
                      </div>
                      <div className="flex items-center gap-0.5 opacity-40">
                        <span className="w-1.5 h-1.5 rounded-full" style={{ backgroundColor: t.swatches.text }} />
                        <span className="w-1.5 h-1.5 rounded-full" style={{ backgroundColor: t.swatches.text }} />
                      </div>
                    </div>
                    <div className="flex-1 flex">
                      <div
                        className="w-10 p-1.5 space-y-1 border-r"
                        style={{
                          backgroundColor: t.swatches.sidebar,
                          borderColor: t.isDark ? "rgba(255,255,255,0.06)" : "rgba(15,23,42,0.08)",
                        }}
                      >
                        <div className="h-2 rounded-sm" style={{ backgroundColor: t.swatches.accent }} />
                        <div className="h-1.5 rounded-sm opacity-20" style={{ backgroundColor: t.swatches.text }} />
                        <div className="h-1.5 rounded-sm opacity-20" style={{ backgroundColor: t.swatches.text }} />
                      </div>
                      <div className="flex-1 p-1.5 space-y-1.5">
                        <div
                          className="h-4 rounded-md px-1.5 flex items-center justify-between"
                          style={{ backgroundColor: t.swatches.surface }}
                        >
                          <span className="w-10 h-1.5 rounded-full opacity-75" style={{ backgroundColor: t.swatches.text }} />
                          <span className="w-4 h-1.5 rounded-full" style={{ backgroundColor: t.swatches.accent }} />
                        </div>
                        <div
                          className="h-4 rounded-md px-1.5 flex items-center justify-between"
                          style={{ backgroundColor: t.swatches.surface }}
                        >
                          <span className="w-12 h-1.5 rounded-full opacity-50" style={{ backgroundColor: t.swatches.text }} />
                          <span className="w-5 h-1.5 rounded-full opacity-35" style={{ backgroundColor: t.swatches.text }} />
                        </div>
                      </div>
                    </div>
                  </div>

                  {/* Theme Caption */}
                  <div className="space-y-1">
                    <div className="flex items-center justify-between gap-2">
                      <span className="font-semibold text-[13px]" style={{ color: "var(--text-primary)" }}>
                        {t.name}
                      </span>
                      {active && (
                        <span
                          className="w-5 h-5 rounded-full flex items-center justify-center shrink-0"
                          style={{ backgroundColor: "var(--accent)", color: "var(--accent-fg)" }}
                        >
                          <Check className="w-3 h-3 stroke-[3]" />
                        </span>
                      )}
                    </div>
                    <div className="text-[11px] leading-relaxed" style={{ color: "var(--text-muted)" }}>
                      {t.description}
                    </div>
                  </div>
                </button>
              );
            })}
          </div>
        </section>

        {/* Uninstall & Scan Preferences */}
        <section className="space-y-3">
          <div className="flex items-center gap-2">
            <Zap className="w-4 h-4" style={{ color: "var(--accent)" }} />
            <h2 className="text-[14px] font-semibold" style={{ color: "var(--text-primary)" }}>
              卸载与扫描行为
            </h2>
          </div>

          <div
            className="rounded-2xl border divide-y"
            style={{
              backgroundColor: "var(--bg-surface)",
              borderColor: "var(--border-subtle)",
            }}
          >
            <ToggleRow
              icon={Zap}
              title="默认优先使用静默卸载模式"
              desc="针对 MSI、NSIS、Inno Setup、Squirrel 等卸载器自动附带免弹窗参数，大幅提升批量清理速度"
              checked={settings.defaultSilent}
              onChange={(v) => onUpdateSettings({ defaultSilent: v })}
            />
            <ToggleRow
              icon={Sparkles}
              title="卸载完成后自动运行深度残留扫描"
              desc="主卸载进程及子进程树彻底退出后，自动调用 BCUninstaller 残留扫描器呈现可清理列表"
              checked={settings.autoScanJunk}
              onChange={(v) => onUpdateSettings({ autoScanJunk: v })}
            />
            <ToggleRow
              icon={HardDrive}
              title="包含未注册的便携软件目录扫描（较慢）"
              desc="启用后将额外扫描 Program Files 等目录中未写入注册表的绿色软件（默认关闭以保持秒级启动）"
              checked={settings.scanDrives}
              onChange={(v) => onUpdateSettings({ scanDrives: v })}
            />
          </div>
        </section>

        {/* Engine & Safety Architecture */}
        <section className="space-y-3">
          <div className="flex items-center gap-2">
            <ShieldCheck className="w-4 h-4" style={{ color: "var(--success)" }} />
            <h2 className="text-[14px] font-semibold" style={{ color: "var(--text-primary)" }}>
              内核与安全护栏
            </h2>
          </div>

          <div
            className="rounded-2xl border p-4 space-y-4"
            style={{
              backgroundColor: "var(--bg-surface)",
              borderColor: "var(--border-subtle)",
            }}
          >
            <div className="grid grid-cols-1 md:grid-cols-2 gap-3">
              <InfoPill
                icon={Cpu}
                title="双引擎架构"
                body={`OpenUninstall v${status?.appVersion ?? "2.0.0"} · 内置 Bulk Crap Uninstaller (UninstallTools) ${status?.bcuEngineVersion ?? "6.3 (Apache-2.0)"}`}
              />
              <InfoPill
                icon={ShieldCheck}
                title="四重防误删安全护栏"
                body="三态 SafetyGate 路径/注册表边界拦截 · 拒绝跟随 NTFS 符号链接/联接点 · 卸载前全类型无损注册表快照 · 独立批次 manifest.json 回滚"
              />
            </div>

            {status && (
              <div className="space-y-2 pt-2 border-t" style={{ borderColor: "var(--border-subtle)" }}>
                <PathRow label="可恢复回收站目录" path={status.trashDir} />
                <PathRow label="注册表备份目录" path={status.backupDir} />
                <PathRow label="安全沙箱目录" path={status.sandboxDir} />
              </div>
            )}
          </div>
        </section>
      </div>
    </div>
  );
}

function ToggleRow({
  icon: Icon,
  title,
  desc,
  checked,
  onChange,
}: {
  icon: React.ComponentType<{ className?: string }>;
  title: string;
  desc: string;
  checked: boolean;
  onChange: (val: boolean) => void;
}) {
  return (
    <div
      className="px-4 py-3.5 flex items-center justify-between gap-4"
      style={{ borderColor: "var(--border-subtle)" }}
    >
      <div className="flex items-start gap-3 min-w-0">
        <div
          className="w-8 h-8 rounded-lg flex items-center justify-center shrink-0 mt-0.5"
          style={{ backgroundColor: "var(--bg-elevated)", color: "var(--accent)" }}
        >
          <Icon className="w-4 h-4" />
        </div>
        <div>
          <div className="text-[13px] font-medium" style={{ color: "var(--text-primary)" }}>
            {title}
          </div>
          <div className="text-[11.5px] mt-0.5" style={{ color: "var(--text-muted)" }}>
            {desc}
          </div>
        </div>
      </div>
      <button
        type="button"
        role="switch"
        aria-checked={checked}
        onClick={() => onChange(!checked)}
        className="w-10 h-5.5 rounded-full p-0.5 transition-colors cursor-pointer shrink-0 flex items-center"
        style={{
          backgroundColor: checked ? "var(--accent)" : "var(--border-main)",
          justifyContent: checked ? "flex-end" : "flex-start",
        }}
      >
        <span className="w-4.5 h-4.5 rounded-full bg-white shadow-xs" />
      </button>
    </div>
  );
}

function InfoPill({
  icon: Icon,
  title,
  body,
}: {
  icon: React.ComponentType<{ className?: string }>;
  title: string;
  body: string;
}) {
  return (
    <div
      className="rounded-xl border p-3 space-y-1"
      style={{
        backgroundColor: "var(--bg-elevated)",
        borderColor: "var(--border-subtle)",
      }}
    >
      <div className="flex items-center gap-1.5 text-[12.5px] font-semibold" style={{ color: "var(--text-primary)" }}>
        <Icon className="w-3.5 h-3.5" />
        <span>{title}</span>
      </div>
      <div className="text-[11.5px] leading-relaxed" style={{ color: "var(--text-secondary)" }}>
        {body}
      </div>
    </div>
  );
}

function PathRow({ label, path }: { label: string; path: string }) {
  return (
    <div className="flex items-center justify-between gap-3 text-[12px]">
      <span className="shrink-0 w-32" style={{ color: "var(--text-muted)" }}>
        {label}
      </span>
      <span className="flex-1 mono truncate text-[11.5px]" style={{ color: "var(--text-secondary)" }}>
        {path}
      </span>
      <button
        type="button"
        onClick={() => bridge.openFolder(path)}
        className="h-7 px-2.5 rounded-lg border text-[11.5px] flex items-center gap-1 cursor-pointer shrink-0"
        style={{
          backgroundColor: "var(--bg-elevated)",
          borderColor: "var(--border-main)",
          color: "var(--text-primary)",
        }}
      >
        <FolderOpen className="w-3 h-3" />
        <span>打开</span>
      </button>
    </div>
  );
}
