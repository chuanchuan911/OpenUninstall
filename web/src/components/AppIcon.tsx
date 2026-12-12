import { useEffect, useState } from "react";

interface AppIconProps {
  src: string;
  name: string;
  size?: number;
}

const PALETTE = [
  "#2563EB",
  "#0D9488",
  "#D97706",
  "#DC2626",
  "#0284C7",
  "#059669",
  "#475569",
  "#4F46E5",
];

function pickColor(name: string): string {
  let hash = 0;
  for (let i = 0; i < name.length; i++) {
    hash = (hash * 31 + name.charCodeAt(i)) | 0;
  }
  return PALETTE[Math.abs(hash) % PALETTE.length];
}

export function AppIcon({ src, name, size = 32 }: AppIconProps) {
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    setFailed(false);
  }, [src]);

  if (!src || failed) {
    const ch = (name.trim()[0] || "?").toUpperCase();
    return (
      <div
        className="shrink-0 rounded-lg flex items-center justify-center font-semibold text-white shadow-xs"
        style={{
          width: size,
          height: size,
          backgroundColor: pickColor(name),
          fontSize: Math.round(size * 0.44),
        }}
      >
        {ch}
      </div>
    );
  }

  return (
    <div
      className="shrink-0 rounded-lg flex items-center justify-center overflow-hidden"
      style={{
        width: size,
        height: size,
        backgroundColor: "color-mix(in srgb, var(--bg-elevated) 70%, transparent)",
      }}
    >
      <img
        src={src}
        alt=""
        width={size - 4}
        height={size - 4}
        loading="lazy"
        decoding="async"
        onError={() => setFailed(true)}
        className="object-contain"
        style={{ width: size - 4, height: size - 4 }}
      />
    </div>
  );
}
