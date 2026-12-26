import { useEffect, useRef, useState } from "react";
import {
  Check,
  Copy,
  Minus,
  Shield,
  Square,
  X,
} from "lucide-react";
import type { SystemStatus, ThemeId, ViewId } from "../types";
import { getThemeMeta, THEMES } from "../lib/themes";
import { bridge } from "../lib/bridge";

interface TopBarProps {
  activeView: ViewId;
  busy: boolean;
  onToast: (msg: string) => void;
  onSelectView: (v: ViewId) => void;
  appCount: number;
  junkCount: number;
  recoveryCount: number;
  loadingApps: boolean;
  theme: ThemeId;
  onThemeChange: (t: ThemeId) => void;
  status: SystemStatus | null;
  maximized: boolean;
}

export function TopBar({
  activeView,
  busy,
  onToast,
  onSelectView,
  appCount,
  junkCount,
  recoveryCount,
  loadingApps,
  theme,
  onThemeChange,
  status,
  maximized,
}: TopBarProps) {
  const [themeOpen, setThemeOpen] = useState(false);
  const popRef = useRef<HTMLDivElement>(null);
  const activeMeta = getThemeMeta(theme);
  const [elevating, setElevating] = useState(false);
  const themeRef = useRef<HTMLButtonElement>(null);
  const reportError = (err: unknown) => onToast(err instanceof Error ? err.message : String(err));

  useEffect(() => {
    if (!themeOpen) return;
    const onDown = (e: MouseEvent) => {
      if (popRef.current && !popRef.current.contains(e.target as Node)) {
        setThemeOpen(false);
      }
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        setThemeOpen(false);
        themeRef.current?.focus();
      }
    };
    window.addEventListener("keydown", onKey, true);
    window.addEventListener("mousedown", onDown);
    return () => {
      window.removeEventListener("keydown", onKey, true);
      window.removeEventListener("mousedown", onDown);
    };
  }, [themeOpen]);

  const handleDrag = (e: React.MouseEvent<HTMLDivElement>) => {
    if (e.button !== 0) return;
    if ((e.target as HTMLElement).closest("button, input, a, [data-no-drag='true']")) return;
    bridge.windowStartDrag().catch(reportError);
  };

  const tabs: { id: ViewId; label: string; count?: number | string }[] = [
    { id: "apps", label: "应用", count: loadingApps ? "…" : appCount },
    { id: "junk", label: "深度残留", count: junkCount > 0 ? junkCount : undefined },
    { id: "recovery", label: "恢复", count: recoveryCount > 0 ? recoveryCount : undefined },
    { id: "settings", label: "设置" },
  ];

  return (
    <header
      onMouseDown={handleDrag}
      onDoubleClick={(e) => {
        if ((e.target as HTMLElement).closest("button, [data-no-drag='true']")) return;
        bridge.windowToggleMaximize().catch(reportError);
      }}
      className="window-bar h-[52px] shrink-0 px-4 flex items-center justify-between border-b select-none"
      style={{
        backgroundColor: "var(--bg-base)",
        borderColor: "var(--hairline)",
      }}
    >
      {/* Left: Quiet Brand Mark */}
      <div className="window-brand flex items-center gap-2.5 w-[220px]">
        <div
          className="w-6.5 h-6.5 rounded-[7px] flex items-center justify-center shrink-0"
          style={{
            backgroundColor: "var(--accent)",
            color: "var(--accent-fg)",
          }}
        >
          <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round">
            <path d="M4 7h16" />
            <path d="M9 7V4.5a1 1 0 0 1 1-1h4a1 1 0 0 1 1 1V7" />
            <path d="M6.5 7l1 12.5A1.5 1.5 0 0 0 9 21h6a1.5 1.5 0 0 0 1.5-1.5L17.5 7" />
          </svg>
        </div>
        <span
          className="font-semibold text-[13.5px] tracking-[-0.01em]"
          style={{ color: "var(--ink-primary)" }}
        >
          OpenUninstall
        </span>
      </div>

      {/* Center: Clean Segmented Pill Navigation */}
      <nav
        data-no-drag="true"
        aria-label="主导航"
        className="flex items-center p-[3px] rounded-full border"
        style={{
          backgroundColor: "var(--bg-control)",
          borderColor: "var(--hairline)",
        }}
      >
        {tabs.map((tab) => {
          const active = activeView === tab.id;
          return (
            <button
              key={tab.id}
              type="button"
              aria-current={active ? "page" : undefined}
              disabled={busy || elevating}
              onClick={() => onSelectView(tab.id)}
              className="h-[30px] px-4 rounded-full text-[12.5px] font-medium flex items-center gap-1.5 transition-all cursor-pointer"
              style={{
                backgroundColor: active ? "var(--accent)" : "transparent",
                color: active ? "var(--accent-fg)" : "var(--ink-secondary)",
              }}
            >
              <span>{tab.label}</span>
              {tab.count !== undefined && (
                <span
                  className="text-[11px] tabular-nums"
                  style={{ opacity: active ? 0.72 : 0.55 }}
                >
                  {tab.count}
                </span>
              )}
            </button>
          );
        })}
      </nav>

      {/* Right: Subtle Theme Dot + Admin + Minimal Window Controls */}
      <div className="window-actions flex items-center justify-end gap-1.5 w-[220px]" data-no-drag="true">
        <div className="relative" ref={popRef}>
          <button
            type="button"
            ref={themeRef}
            aria-expanded={themeOpen}
            onClick={() => setThemeOpen((v) => !v)}
            className="h-7 px-2.5 rounded-full border flex items-center gap-1.5 text-[11.5px] transition-colors cursor-pointer"
            style={{
              backgroundColor: themeOpen ? "var(--bg-control-hover)" : "transparent",
              borderColor: "var(--hairline)",
              color: "var(--ink-secondary)",
            }}
            title="切换主题"
          >
            <span
              className="w-2.5 h-2.5 rounded-full border shrink-0"
              style={{
                backgroundColor: activeMeta.swatches.stage,
                borderColor: activeMeta.swatches.accent,
                boxShadow: `inset 0 0 0 2px ${activeMeta.swatches.accent}`,
              }}
            />
            <span>{activeMeta.name}</span>
          </button>

          {themeOpen && (
            <div
              className="absolute right-0 mt-2 w-56 rounded-2xl p-1.5 z-50 animate-in"
              style={{
                backgroundColor: "var(--bg-elevated)",
                boxShadow: "var(--shadow-popover)",
              }}
            >
              {THEMES.map((t) => {
                const selected = t.id === theme;
                return (
                  <button
                    key={t.id}
                    type="button"
                    aria-pressed={selected}
                    onClick={() => {
                      themeRef.current?.focus();
                      onThemeChange(t.id);
                      setThemeOpen(false);
                    }}
                    className="w-full px-2.5 py-2 rounded-xl flex items-center justify-between gap-2.5 text-left transition-colors cursor-pointer"
                    style={{
                      backgroundColor: selected ? "var(--bg-control-hover)" : "transparent",
                    }}
                  >
                    <div className="flex items-center gap-2.5 min-w-0">
                      <span
                        className="w-5 h-5 rounded-full border flex items-center justify-center shrink-0"
                        style={{
                          backgroundColor: t.swatches.canvas,
                          borderColor: "var(--hairline-strong)",
                        }}
                      >
                        <span
                          className="w-2 h-2 rounded-full"
                          style={{ backgroundColor: t.swatches.accent }}
                        />
                      </span>
                      <div className="min-w-0">
                        <div className="text-[12.5px] font-medium" style={{ color: "var(--ink-primary)" }}>
                          {t.name}
                        </div>
                        <div className="text-[10.5px] truncate" style={{ color: "var(--ink-muted)" }}>
                          {t.subtitle}
                        </div>
                      </div>
                    </div>
                    {selected && <Check className="w-3.5 h-3.5 shrink-0" style={{ color: "var(--ink-primary)" }} />}
                  </button>
                );
              })}
            </div>
          )}
        </div>

        {/* Quiet Elevation Action */}
        <button
          type="button"
          disabled={busy || elevating || !status || status.isElevated}
          aria-label={status?.isElevated ? "管理员" : "以管理员身份重启"}
          onClick={async () => {
            setElevating(true);
            try {
              await bridge.relaunchAdmin();
            } catch (err) {
              reportError(err);
            } finally {
              setElevating(false);
            }
          }}
          className="h-7 px-2 rounded-full flex items-center gap-1 text-[11.5px] transition-colors cursor-pointer"
          style={{
            color: status?.isElevated ? "var(--success)" : "var(--ink-muted)",
            backgroundColor: status?.isElevated ? "var(--success-soft)" : "transparent",
          }}
          title={status?.isElevated ? "当前已获得管理员权限" : "点击以管理员身份重启"}
        >
          <Shield className="w-3.5 h-3.5" />
          <span className="hidden xl:inline">{status?.isElevated ? "管理员" : "提权"}</span>
        </button>

        {/* Window Controls */}
        <div
          className="flex items-center ml-1 pl-1.5 border-l"
          style={{ borderColor: "var(--hairline)" }}
        >
          <button
            type="button"
            onClick={() => bridge.windowMinimize().catch(reportError)}
            className="w-7.5 h-7 rounded-md flex items-center justify-center transition-colors hover:bg-white/8 cursor-pointer"
            style={{ color: "var(--ink-secondary)" }}
            title="最小化"
          >
            <Minus className="w-3.5 h-3.5" />
          </button>
          <button
            type="button"
            onClick={() => bridge.windowToggleMaximize().catch(reportError)}
            className="w-7.5 h-7 rounded-md flex items-center justify-center transition-colors hover:bg-white/8 cursor-pointer"
            style={{ color: "var(--ink-secondary)" }}
            title={maximized ? "还原" : "最大化"}
          >
            {maximized ? <Copy className="w-3 h-3" /> : <Square className="w-3 h-3" />}
          </button>
          <button
            type="button"
            disabled={busy || elevating}
            onClick={() => bridge.windowClose().catch(reportError)}
            className="w-7.5 h-7 rounded-md flex items-center justify-center transition-colors hover:bg-[#e5484d] hover:text-white cursor-pointer"
            style={{ color: "var(--ink-secondary)" }}
            title="关闭"
          >
            <X className="w-3.5 h-3.5" />
          </button>
        </div>
      </div>
    </header>
  );
}
