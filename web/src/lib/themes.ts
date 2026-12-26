import type { ThemeId } from "../types";

export interface ThemeMeta {
  id: ThemeId;
  name: string;
  subtitle: string;
  isDark: boolean;
  bgHex: string;
  swatches: {
    canvas: string;
    stage: string;
    accent: string;
    danger: string;
    ink: string;
  };
}

export const THEMES: ThemeMeta[] = [
  {
    id: "obsidian",
    name: "墨玉黑曜",
    subtitle: "极简中性深炭，不抢应用图标原色",
    isDark: true,
    bgHex: "#0A0A0B",
    swatches: {
      canvas: "#0A0A0B",
      stage: "#111113",
      accent: "#FAFAFA",
      danger: "#E5484D",
      ink: "#F4F4F5",
    },
  },
  {
    id: "paper",
    name: "素纸暖白",
    subtitle: "温润纸感浅色，极净克制日间美学",
    isDark: false,
    bgHex: "#FAF9F7",
    swatches: {
      canvas: "#FAF9F7",
      stage: "#FFFFFF",
      accent: "#18181B",
      danger: "#DC2626",
      ink: "#18181B",
    },
  },
  {
    id: "nordic",
    name: "北欧雾蓝",
    subtitle: "低饱和峡湾冷灰与清透冰川强调",
    isDark: true,
    bgHex: "#0C1014",
    swatches: {
      canvas: "#0C1014",
      stage: "#11171D",
      accent: "#38BDF8",
      danger: "#F43F5E",
      ink: "#EEF4F8",
    },
  },
  {
    id: "forest",
    name: "松烟黛绿",
    subtitle: "沉静深林炭绿与温和翡翠点缀",
    isDark: true,
    bgHex: "#0B0F0D",
    swatches: {
      canvas: "#0B0F0D",
      stage: "#111714",
      accent: "#34D399",
      danger: "#FB7185",
      ink: "#ECF4F0",
    },
  },
];

export function normalizeThemeId(raw: string | null | undefined): ThemeId | null {
  if (typeof raw !== "string" || !raw) return null;
  const key = raw.toLowerCase();
  if (key === "obsidian" || key === "mono" || key === "dark") return "obsidian";
  if (key === "paper" || key === "light") return "paper";
  if (key === "nordic" || key === "slate") return "nordic";
  if (key === "forest" || key === "emerald") return "forest";
  return null;
}

export function getThemeMeta(id: ThemeId): ThemeMeta {
  return THEMES.find((t) => t.id === id) ?? THEMES[0];
}

export function formatSizeKb(kb: number): string {
  if (!Number.isFinite(kb) || kb <= 0) return "—";
  if (kb < 1024) return `${kb} KB`;
  const mb = kb / 1024;
  if (mb < 1024) return `${mb >= 100 ? mb.toFixed(0) : mb.toFixed(1)} MB`;
  const gb = mb / 1024;
  return `${gb >= 10 ? gb.toFixed(1) : gb.toFixed(2)} GB`;
}
