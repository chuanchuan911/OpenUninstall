import { useEffect, useRef, useState } from "react";
import {
  Check,
  Minus,
  Palette,
  Search,
  ShieldAlert,
  ShieldCheck,
  Square,
  Copy,
  X,
} from "lucide-react";
import type { SystemStatus, ThemeId } from "../types";
import { getThemeMeta, THEMES } from "../lib/themes";
import { bridge } from "../lib/bridge";

interface TitleBarProps {
  query: string;
  onQueryChange: (val: string) => void;
  matchCount: number;
  totalCount: number;
  theme: ThemeId;
  onThemeChange: (t: ThemeId) => void;
  status: SystemStatus | null;
  maximized: boolean;
  searchInputRef: React.RefObject<HTMLInputElement | null>;
}

export function TitleBar({
  query,
  onQueryChange,
  matchCount,
  totalCount,
  theme,
  onThemeChange,
  status,
  maximized,
  searchInputRef,
}: TitleBarProps) {
  const [themeMenuOpen, setThemeMenuOpen] = useState(false);
  const menuRef = useRef<HTMLDivElement>(null);
  const activeMeta = getThemeMeta(theme);

  useEffect(() => {
    if (!themeMenuOpen) return;
    const onDown = (e: MouseEvent) => {
      if (menuRef.current && !menuRef.current.contains(e.target as Node)) {
        setThemeMenuOpen(false);
      }
    };
    window.addEventListener("mousedown", onDown);
    return () => window.removeEventListener("mousedown", onDown);
  }, [themeMenuOpen]);

  const handleDragMouseDown = (e: React.MouseEvent<HTMLDivElement>) => {
    if (e.button !== 0) return;
    const target = e.target as HTMLElement;
    if (target.closest("button, input, a, [data-no-drag='true']")) return;
    bridge.windowStartDrag();
  };

  return (
    <header
      onMouseDown={handleDragMouseDown}
      onDoubleClick={(e) => {
        if ((e.target as HTMLElement).closest("button, input, [data-no-drag='true']")) return;
        bridge.windowToggleMaximize();
      }}
      className="h-12 shrink-0 flex items-center justify-between px-3 border-b select-none"
      style={{
        backgroundColor: "var(--bg-sidebar)",
        borderColor: "var(--border-subtle)",
      }}
    >
      {/* Left: Brand Identity */}
      <div className="flex items-center gap-2.5 min-w-[200px]">
        <div
          className="w-7 h-7 rounded-lg flex items-center justify-center shrink-0"
          style={{
            backgroundColor: "var(--accent)",
            color: "var(--accent-fg)",
          }}
        >
          <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.3" strokeLinecap="round" strokeLinejoin="round">
            <path d="M3 6h18" />
            <path d="M8 6V4a1 1 0 0 1 1-1h6a1 1 0 0 1 1 1v2" />
            <path d="M6 6l1 14a2 2 0 0 0 2 2h6a2 2 0 0 0 2-2l1-14" />
            <path d="M10 11v6" />
            <path d="M14 11v6" />
          </svg>
        </div>
        <div className="flex items-baseline gap-2">
          <span className="font-semibold text-[14px] tracking-tight" style={{ color: "var(--text-primary)" }}>
            OpenUninstall
          </span>
          <span
            className="text-[10.5px] font-medium px-1.5 py-0.5 rounded-md tabular-nums"
            style={{
              backgroundColor: "var(--accent-soft)",
              color: "var(--accent)",
            }}
          >
            v2 · BCU 6.3
          </span>
        </div>
      </div>

      {/* Center: Command-style Global Search */}
      <div className="flex-1 max-w-[440px] mx-4" data-no-drag="true">
        <div
          className="relative flex items-center h-8 rounded-lg border transition-colors"
          style={{
            backgroundColor: "var(--bg-input)",
            borderColor: query ? "var(--accent-border)" : "var(--border-main)",
          }}
        >
          <Search
            className="w-3.5 h-3.5 ml-2.5 shrink-0"
            style={{ color: query ? "var(--accent)" : "var(--text-muted)" }}
          />
          <input
            ref={searchInputRef}
            type="text"
            value={query}
            onChange={(e) => onQueryChange(e.target.value)}
            placeholder="搜索已装程序、发布商或安装路径…"
            className="w-full h-full bg-transparent px-2 text-[12.5px] outline-none placeholder:opacity-60"
            style={{ color: "var(--text-primary)" }}
          />
          {query ? (
            <div className="flex items-center gap-1.5 pr-1.5">
              <span
                className="text-[11px] tabular-nums px-1.5 py-0.5 rounded"
                style={{
                  backgroundColor: "var(--bg-surface)",
                  color: "var(--text-secondary)",
                }}
              >
                {matchCount}/{totalCount}
              </span>
              <button
                type="button"
                onClick={() => onQueryChange("")}
                className="p-0.5 rounded hover:opacity-80 cursor-pointer"
                style={{ color: "var(--text-muted)" }}
                title="清空搜索"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            </div>
          ) : (
            <kbd
              className="mr-2 px-1.5 py-0.5 text-[10px] rounded border font-sans shrink-0"
              style={{
                backgroundColor: "var(--bg-surface)",
                borderColor: "var(--border-main)",
                color: "var(--text-muted)",
              }}
            >
              Ctrl+F
            </kbd>
          )}
        </div>
      </div>

      {/* Right: Theme Picker + Privilege Badge + Window Controls */}
      <div className="flex items-center gap-1.5" data-no-drag="true">
        {/* Theme Switcher Popover */}
        <div className="relative" ref={menuRef}>
          <button
            type="button"
            onClick={() => setThemeMenuOpen((v) => !v)}
            className="h-7.5 px-2.5 rounded-lg border flex items-center gap-1.5 text-[12px] font-medium transition-colors cursor-pointer"
            style={{
              backgroundColor: themeMenuOpen ? "var(--bg-elevated)" : "var(--bg-surface)",
              borderColor: "var(--border-main)",
              color: "var(--text-secondary)",
            }}
            title="切换界面主题与配色"
          >
            <span
              className="w-2.5 h-2.5 rounded-full border border-white/20 shrink-0"
              style={{ backgroundColor: activeMeta.swatches.accent }}
            />
            <Palette className="w-3.5 h-3.5" />
            <span>{activeMeta.name}</span>
          </button>

          {themeMenuOpen && (
            <div
              className="absolute right-0 mt-1.5 w-60 rounded-xl border p-1.5 z-50 animate-modal"
              style={{
                backgroundColor: "var(--bg-elevated)",
                borderColor: "var(--border-main)",
                boxShadow: "var(--shadow-float)",
              }}
            >
              <div
                className="px-2.5 py-1.5 text-[11px] font-medium"
                style={{ color: "var(--text-muted)" }}
              >
                选择界面配色主题
              </div>
              {THEMES.map((t) => {
                const selected = t.id === theme;
                return (
                  <button
                    key={t.id}
                    type="button"
                    onClick={() => {
                      onThemeChange(t.id);
                      setThemeMenuOpen(false);
                    }}
                    className="w-full px-2.5 py-2 rounded-lg flex items-center justify-between gap-2 text-left transition-colors cursor-pointer"
                    style={{
                      backgroundColor: selected ? "var(--accent-soft)" : "transparent",
                    }}
                  >
                    <div className="flex items-center gap-2.5 min-w-0">
                      <div
                        className="w-6 h-6 rounded-md border flex items-center justify-center shrink-0 overflow-hidden"
                        style={{
                          backgroundColor: t.swatches.canvas,
                          borderColor: "var(--border-main)",
                        }}
                      >
                        <div
                          className="w-2.5 h-2.5 rounded-full"
                          style={{ backgroundColor: t.swatches.accent }}
                        />
                      </div>
                      <div className="min-w-0">
                        <div className="text-[12.5px] font-medium truncate" style={{ color: "var(--text-primary)" }}>
                          {t.name}
                        </div>
                        <div className="text-[11px] truncate" style={{ color: "var(--text-muted)" }}>
                          {t.englishName}
                        </div>
                      </div>
                    </div>
                    {selected && <Check className="w-4 h-4 shrink-0" style={{ color: "var(--accent)" }} />}
                  </button>
                );
              })}
            </div>
          )}
        </div>

        {/* Elevation Status Pill */}
        {status?.isElevated ? (
          <div
            className="h-7.5 px-2.5 rounded-lg flex items-center gap-1.5 text-[11.5px] font-medium"
            style={{
              backgroundColor: "var(--success-soft)",
              color: "var(--success)",
            }}
            title="当前已具备管理员权限，可执行系统级程序卸载与清理"
          >
            <ShieldCheck className="w-3.5 h-3.5" />
            <span>管理员</span>
          </div>
        ) : (
          <button
            type="button"
            onClick={() => bridge.relaunchAdmin()}
            className="h-7.5 px-2.5 rounded-lg flex items-center gap-1.5 text-[11.5px] font-medium transition-opacity hover:opacity-90 cursor-pointer"
            style={{
              backgroundColor: "var(--warning-soft)",
              color: "var(--warning)",
            }}
            title="点击以管理员身份重启，用于彻底卸载系统级软件与 HKLM 注册表残留"
          >
            <ShieldAlert className="w-3.5 h-3.5" />
            <span>提权运行</span>
          </button>
        )}

        {/* Native Window Controls */}
        <div
          className="flex items-center ml-1 pl-1.5 border-l"
          style={{ borderColor: "var(--border-subtle)" }}
        >
          <button
            type="button"
            onClick={() => bridge.windowMinimize()}
            className="w-8 h-7.5 rounded-md flex items-center justify-center transition-colors hover:bg-white/10 cursor-pointer"
            style={{ color: "var(--text-secondary)" }}
            title="最小化"
          >
            <Minus className="w-3.5 h-3.5" />
          </button>
          <button
            type="button"
            onClick={() => bridge.windowToggleMaximize()}
            className="w-8 h-7.5 rounded-md flex items-center justify-center transition-colors hover:bg-white/10 cursor-pointer"
            style={{ color: "var(--text-secondary)" }}
            title={maximized ? "还原" : "最大化"}
          >
            {maximized ? <Copy className="w-3 h-3" /> : <Square className="w-3 h-3" />}
          </button>
          <button
            type="button"
            onClick={() => bridge.windowClose()}
            className="w-8 h-7.5 rounded-md flex items-center justify-center transition-colors hover:bg-red-500 hover:text-white cursor-pointer"
            style={{ color: "var(--text-secondary)" }}
            title="关闭"
          >
            <X className="w-4 h-4" />
          </button>
        </div>
      </div>
    </header>
  );
}
