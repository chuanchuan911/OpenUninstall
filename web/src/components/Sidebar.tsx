import {
  Boxes,
  HardDrive,
  History,
  Settings2,
  ShieldCheck,
  Sparkles,
} from "lucide-react";
import type { ViewId } from "../types";
import { formatSizeKb } from "../lib/themes";

interface SidebarProps {
  activeView: ViewId;
  onSelectView: (v: ViewId) => void;
  appCount: number;
  totalSizeKb: number;
  junkCount: number;
  recoveryCount: number;
  loadingApps: boolean;
}

export function Sidebar({
  activeView,
  onSelectView,
  appCount,
  totalSizeKb,
  junkCount,
  recoveryCount,
  loadingApps,
}: SidebarProps) {
  const navItems: {
    id: ViewId;
    label: string;
    desc: string;
    icon: React.ComponentType<{ className?: string }>;
    badge?: string | number;
  }[] = [
    {
      id: "apps",
      label: "已装程序",
      desc: "极速扫描与批量卸载",
      icon: Boxes,
      badge: loadingApps ? "…" : appCount,
    },
    {
      id: "junk",
      label: "深度残留",
      desc: "BCU 多引擎精准清扫",
      icon: Sparkles,
      badge: junkCount > 0 ? junkCount : undefined,
    },
    {
      id: "recovery",
      label: "恢复中心",
      desc: "批次回收站与注册表回滚",
      icon: History,
      badge: recoveryCount > 0 ? recoveryCount : undefined,
    },
    {
      id: "settings",
      label: "设置与安全",
      desc: "主题切换与安全闸门",
      icon: Settings2,
    },
  ];

  return (
    <aside
      className="w-[216px] shrink-0 flex flex-col justify-between border-r p-3"
      style={{
        backgroundColor: "var(--bg-sidebar)",
        borderColor: "var(--border-subtle)",
      }}
    >
      <nav className="space-y-1">
        <div
          className="px-2.5 pb-1.5 text-[11px] font-medium tracking-wide uppercase"
          style={{ color: "var(--text-muted)" }}
        >
          工作台
        </div>
        {navItems.map((item) => {
          const Icon = item.icon;
          const active = activeView === item.id;
          return (
            <button
              key={item.id}
              type="button"
              onClick={() => onSelectView(item.id)}
              className="relative w-full px-3 py-2.5 rounded-xl flex items-center gap-3 text-left transition-all cursor-pointer group"
              style={{
                backgroundColor: active ? "var(--accent-soft)" : "transparent",
                color: active ? "var(--text-primary)" : "var(--text-secondary)",
              }}
            >
              {active && (
                <span
                  className="absolute left-0 top-2.5 bottom-2.5 w-[3px] rounded-r-full"
                  style={{ backgroundColor: "var(--accent)" }}
                />
              )}
              <div
                className="w-8 h-8 rounded-lg flex items-center justify-center shrink-0 transition-colors"
                style={{
                  backgroundColor: active
                    ? "var(--accent)"
                    : "color-mix(in srgb, var(--bg-surface) 80%, transparent)",
                  color: active ? "var(--accent-fg)" : "var(--text-secondary)",
                }}
              >
                <Icon className="w-4 h-4" />
              </div>
              <div className="min-w-0 flex-1">
                <div className="flex items-center justify-between gap-1.5">
                  <span className="font-medium text-[13px] truncate">{item.label}</span>
                  {item.badge !== undefined && (
                    <span
                      className="text-[11px] font-medium px-1.5 py-0.5 rounded-md tabular-nums shrink-0"
                      style={{
                        backgroundColor: active
                          ? "color-mix(in srgb, var(--accent) 22%, transparent)"
                          : "var(--bg-surface)",
                        color: active ? "var(--accent)" : "var(--text-muted)",
                      }}
                    >
                      {item.badge}
                    </span>
                  )}
                </div>
                <div className="text-[11px] truncate mt-0.5" style={{ color: "var(--text-muted)" }}>
                  {item.desc}
                </div>
              </div>
            </button>
          );
        })}
      </nav>

      {/* Bottom Compact Telemetry Card */}
      <div className="space-y-2.5">
        <div
          className="rounded-xl border p-3 space-y-2.5"
          style={{
            backgroundColor: "var(--bg-surface)",
            borderColor: "var(--border-subtle)",
          }}
        >
          <div className="flex items-center justify-between">
            <span className="text-[11px] font-medium flex items-center gap-1.5" style={{ color: "var(--text-muted)" }}>
              <HardDrive className="w-3.5 h-3.5" />
              已识别体积
            </span>
            <span className="text-[12.5px] font-semibold tabular-nums" style={{ color: "var(--text-primary)" }}>
              {formatSizeKb(totalSizeKb)}
            </span>
          </div>
          <div
            className="h-px w-full"
            style={{ backgroundColor: "var(--border-subtle)" }}
          />
          <div className="flex items-center gap-2 text-[11.5px]" style={{ color: "var(--success)" }}>
            <ShieldCheck className="w-3.5 h-3.5 shrink-0" />
            <span className="truncate">三态安全闸门 + 无损回滚</span>
          </div>
        </div>
      </div>
    </aside>
  );
}
