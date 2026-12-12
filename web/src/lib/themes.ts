import type { ThemeId } from "../types";

export interface ThemeMeta {
  id: ThemeId;
  name: string;
  englishName: string;
  description: string;
  isDark: boolean;
  bgHex: string;
  swatches: {
    canvas: string;
    sidebar: string;
    surface: string;
    accent: string;
    text: string;
  };
}

export const THEMES: ThemeMeta[] = [
  {
    id: "slate",
    name: "曜石蓝",
    englishName: "Fluent Slate",
    description: "沉稳深灰底色搭配冷锐蓝强调，适合长时间专业工具操作",
    isDark: true,
    bgHex: "#0E1015",
    swatches: {
      canvas: "#0E1015",
      sidebar: "#12151C",
      surface: "#171C26",
      accent: "#3B82F6",
      text: "#F1F5F9",
    },
  },
  {
    id: "emerald",
    name: "翡翠净域",
    englishName: "Emerald Clean",
    description: "深林墨绿与清透翡翠主色，呼应洁净清理与安全回滚理念",
    isDark: true,
    bgHex: "#0B110F",
    swatches: {
      canvas: "#0B110F",
      sidebar: "#0F1714",
      surface: "#14201C",
      accent: "#10B981",
      text: "#ECFDF5",
    },
  },
  {
    id: "mono",
    name: "极简暗墨",
    englishName: "Monochrome Studio",
    description: "纯黑白灰极客高对比度风格，零视觉干扰，数据信息至上",
    isDark: true,
    bgHex: "#0A0B0D",
    swatches: {
      canvas: "#0A0B0D",
      sidebar: "#0F1013",
      surface: "#15171C",
      accent: "#E5E7EB",
      text: "#F8FAFC",
    },
  },
  {
    id: "light",
    name: "瓷白清透",
    englishName: "Ceramic Light",
    description: "现代 Windows 11 明亮瓷白质感，清爽通透，日间办公首选",
    isDark: false,
    bgHex: "#F5F6F8",
    swatches: {
      canvas: "#F5F6F8",
      sidebar: "#FFFFFF",
      surface: "#FFFFFF",
      accent: "#2563EB",
      text: "#0F172A",
    },
  },
];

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
