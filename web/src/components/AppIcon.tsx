import { useEffect, useState } from "react";

interface AppIconProps {
  src: string;
  name: string;
  size?: number;
  elevated?: boolean;
}

const MUTED_MONOS = [
  "#3F3F46",
  "#334155",
  "#475569",
  "#374151",
  "#44403C",
  "#27272A",
];

function pickTone(name: string): string {
  let h = 0;
  for (let i = 0; i < name.length; i++) h = (h * 31 + name.charCodeAt(i)) | 0;
  return MUTED_MONOS[Math.abs(h) % MUTED_MONOS.length];
}

export function AppIcon({ src, name, size = 34, elevated = false }: AppIconProps) {
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    setFailed(false);
  }, [src]);

  if (!src || failed) {
    const ch = (Array.from(name.trim())[0] || "?").toUpperCase();
    return (
      <div
        aria-hidden="true"
        className="shrink-0 flex items-center justify-center font-semibold text-white/90"
        style={{
          width: size,
          height: size,
          borderRadius: Math.round(size * 0.24),
          backgroundColor: pickTone(name),
          fontSize: Math.round(size * 0.42),
          boxShadow: elevated ? "var(--shadow-icon)" : undefined,
        }}
      >
        {ch}
      </div>
    );
  }

  return (
    <div
      className="shrink-0 flex items-center justify-center"
      style={{
        width: size,
        height: size,
        borderRadius: elevated ? Math.round(size * 0.24) : Math.round(size * 0.2),
        backgroundColor: elevated ? "var(--bg-control)" : "transparent",
        border: elevated ? "1px solid var(--hairline)" : undefined,
        boxShadow: elevated ? "var(--shadow-icon)" : undefined,
      }}
    >
      <img
        src={src}
        alt=""
        width={elevated ? size - 14 : size - 2}
        height={elevated ? size - 14 : size - 2}
        loading="lazy"
        decoding="async"
        onError={() => setFailed(true)}
        className="object-contain"
        style={{
          width: elevated ? size - 14 : size - 2,
          height: elevated ? size - 14 : size - 2,
        }}
      />
    </div>
  );
}
