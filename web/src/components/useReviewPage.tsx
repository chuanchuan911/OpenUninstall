import { useEffect, useState } from "react";

const pageSize = 25;

// Paging limits rendered rows only. Decisions, totals and RPCs always use the full batch.
export function useReviewPage(count: number, label: string) {
  const [requested, setPage] = useState(0);
  const last = Math.max(0, Math.ceil(count / pageSize) - 1);
  const page = Math.min(requested, last);
  useEffect(() => {
    if (page !== requested) setPage(page);
  }, [page, requested]);

  const start = page * pageSize;
  const end = Math.min(start + pageSize, count);
  const link = (text: string, target: number) => (
    <button type="button" className="cursor-pointer p-1" disabled={target < 0 || target > last || target === page}
      aria-label={label + text} onClick={() => setPage(target)}>{text}</button>
  );
  const controls = last > 0 && (
    <nav aria-label={label + "分页"} className="flex flex-wrap items-center justify-between gap-1 text-[12px]">
      <span aria-live="polite" className="tabular-nums">{start + 1}–{end} / {count} 项</span>
      <div className="flex gap-1" style={{ color: "var(--accent)" }}>
        {link("首页", 0)}
        {link("上一页", page - 1)}
        {link("下一页", page + 1)}
        {link("末页", last)}
      </div>
    </nav>
  );
  return { start, end, controls };
}
