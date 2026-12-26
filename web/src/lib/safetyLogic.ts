import type { AppItem, JunkItem } from "../types";

export function isCriticalApp(app: Pick<AppItem, "isProtected" | "riskLevel">): boolean {
  return Boolean(app.isProtected || app.riskLevel === "critical");
}

export function computeBulkSelectableIds(filtered: AppItem[]): string[] {
  return filtered.filter((a) => !isCriticalApp(a)).map((a) => a.id);
}

/**
 * 批量切换当前可见列表中的“非高危普通应用”：
 * - 绝不通过一键全选把硬件驱动或受保护系统组件加入批量卸载队列；
 * - 若当前可见安全项已全部选中，则仅取消当前可见项，避免意外改动；清空全部应走显式「清空已选」。
 */
export function toggleVisibleSafeSelection(selectedIds: Set<string>, filtered: AppItem[]): Set<string> {
  const safeIds = computeBulkSelectableIds(filtered);
  const next = new Set(selectedIds);
  if (safeIds.length === 0) return next;

  const allSafeSelected = safeIds.every((id) => next.has(id));
  if (allSafeSelected) {
    for (const id of safeIds) next.delete(id);
  } else {
    for (const id of safeIds) next.add(id);
  }
  return next;
}

export function countHiddenSelected(selectedIds: Set<string>, filtered: AppItem[]): number {
  if (selectedIds.size === 0) return 0;
  const visible = new Set(filtered.map((a) => a.id));
  let hidden = 0;
  for (const id of selectedIds) {
    if (!visible.has(id)) hidden++;
  }
  return hidden;
}

/**
 * 单选 / Shift 范围选择：
 * - Shift 范围批量连选时，自动跳过范围中间的 critical 高危硬件驱动与受保护系统组件（直接点选该项本身除外）；
 * - 若锚点已因切换筛选/搜索不在当前可见列表中，自动退化为普通单项切换。
 */
export function computeRangeSelection(
  selectedIds: Set<string>,
  orderedIds: string[],
  anchorId: string | null,
  clickedId: string,
  shiftKey: boolean,
  appsById: Map<string, AppItem>
): Set<string> {
  const next = new Set(selectedIds);
  if (shiftKey && anchorId) {
    const a = orderedIds.indexOf(anchorId);
    const b = orderedIds.indexOf(clickedId);
    if (a !== -1 && b !== -1) {
      const [start, end] = a < b ? [a, b] : [b, a];
      for (let i = start; i <= end; i++) {
        const id = orderedIds[i];
        const app = appsById.get(id);
        if (id !== clickedId && app && isCriticalApp(app)) continue;
        next.add(id);
      }
      return next;
    }
  }
  if (next.has(clickedId)) next.delete(clickedId);
  else next.add(clickedId);
  return next;
}

export interface UninstallCommandPreview {
  command: string;
  modeLabel: string;
  willBackupReg: boolean;
  needsAdminHint: boolean;
}

export function resolveEffectiveUninstallCommand(
  app: AppItem,
  requestedSilent: boolean,
  isElevated: boolean
): UninstallCommandPreview {
  const critical = isCriticalApp(app);
  const isSteam = app.source === "Steam" || app.uninstallerKind === "Steam";
  const isSimpleDelete = app.uninstallerKind === "便携/直接删除";
  const effectiveSilent = critical || isSteam || isSimpleDelete ? false : requestedSilent;
  const willBackupReg = Boolean(app.registryPath && app.registryPath.trim().length > 0);
  const needsAdminHint = app.scope !== "user" && !isElevated;

  if (isSimpleDelete) {
    return {
      command: app.installLocation
        ? `[安全接管 -> 可回滚批次回收站] ${app.installLocation}`
        : "[安全接管 -> 无有效安装目录]",
      modeLabel: "安全回收站接管",
      willBackupReg,
      needsAdminHint,
    };
  }

  if (isSteam) {
    return {
      command: app.uninstallString || "Steam 官方客户端卸载协议",
      modeLabel: "Steam 官方交互",
      willBackupReg,
      needsAdminHint: false,
    };
  }

  const rawCmd =
    effectiveSilent && app.quietPossible && app.quietUninstallString
      ? app.quietUninstallString
      : app.uninstallString || app.quietUninstallString || "无可用卸载命令";

  return {
    command: rawCmd,
    modeLabel: critical
      ? "高危交互向导（强制禁用静默）"
      : effectiveSilent
      ? "极速静默卸载"
      : "标准交互卸载",
    willBackupReg,
    needsAdminHint,
  };
}

/**
 * 残留列表勾选态同步：
 * - 仅当出现全新扫描产生的 ID 时按默认安全规则重新初始化；
 * - 局部清理后列表缩减时，绝不重新勾回用户已手动取消的项。
 */
export function reconcileJunkSelection(
  prevSelected: Set<string>,
  prevKnownIds: Set<string>,
  nextItems: JunkItem[]
): { nextSelected: Set<string>; nextKnownIds: Set<string> } {
  const validIds = new Set(nextItems.map((j) => j.id));
  if (nextItems.length === 0) {
    return { nextSelected: new Set(), nextKnownIds: validIds };
  }

  let hasBrandNewId = false;
  for (const id of validIds) {
    if (!prevKnownIds.has(id)) {
      hasBrandNewId = true;
      break;
    }
  }

  if (hasBrandNewId) {
    const defaults = new Set<string>();
    for (const j of nextItems) {
      if (j.defaultChecked && j.safetyAllowed) defaults.add(j.id);
    }
    return { nextSelected: defaults, nextKnownIds: validIds };
  }

  const kept = new Set<string>();
  for (const id of prevSelected) {
    if (validIds.has(id)) kept.add(id);
  }
  return { nextSelected: kept, nextKnownIds: validIds };
}
