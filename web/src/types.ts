export type ThemeId = "obsidian" | "paper" | "nordic" | "forest";
export type ViewId = "apps" | "junk" | "recovery" | "settings";

export interface UninstallPlan {
  command: string;
  modeLabel: string;
  willBackupReg: boolean;
  needsAdminHint: boolean;
  allowed: boolean;
  reason: string;
  token: string;
}

export interface AppItem {
  id: string;
  name: string;
  publisher: string;
  version: string;
  installDate: string;
  sizeKb: number;
  source: string;
  uninstallerKind: string;
  architecture: string;
  scope: string;
  installLocation: string;
  registryPath: string;
  uninstallString: string;
  quietUninstallString: string;
  quietPossible: boolean;
  uninstallPossible: boolean;
  isProtected: boolean;
  isOrphaned: boolean;
  hasStartups: boolean;
  isValid: boolean;
  riskLevel?: "normal" | "caution" | "critical" | string;
  riskReason?: string;
  certPublisher: string;
  certValid: boolean | null;
  iconUrl: string;
  standardPlan?: UninstallPlan | null;
  silentPlan?: UninstallPlan | null;
}

export interface JunkItem {
  id: string;
  appId: string;
  appName: string;
  kind: string;
  kindLabel: string;
  path: string;
  valueName: string;
  detail: string;
  sizeKb: number;
  confidence: "veryGood" | "good" | "questionable" | "bad" | string;
  confidenceLabel: string;
  confidenceScore: number;
  reasons: string[];
  safetyAllowed: boolean;
  safetyReason: string;
  defaultChecked: boolean;
}

export interface UninstallAppResult {
  appId: string;
  appName: string;
  ok: boolean;
  timedOut: boolean;
  executionUncertain?: boolean;
  exitCode: number;
  backupPath: string;
  error: string;
}

export interface UninstallBatchResult {
  ok: boolean;
  results: UninstallAppResult[];
  detectedJunk: JunkItem[];
}

export interface CleanJunkResult {
  ok: boolean;
  deleted: number;
  failed: number;
  blocked: number;
  freedKb: number;
  trashDir: string;
  manifestPath: string;
  cleanedIds?: string[];
  errors: string[];
}

export interface RecoveryItem {
  id: string;
  kind: "batch" | "regBackup" | string;
  kindLabel: string;
  targetName: string;
  created: string;
  summary: string;
  filePath: string;
  itemCount: number;
  sizeKb: number;
}

export interface RestoreResult {
  busy?: boolean;
  ok: boolean;
  dryRun: boolean;
  restored: number;
  failed: number;
  summary: string;
  error: string;
  details: string[];
}

export interface ProgressEvent {
  channel: string;
  stage: string;
  message: string;
  current: number;
  total: number;
  appId?: string | null;
}

export interface SystemStatus {
  isElevated: boolean;
  appVersion: string;
  bcuEngineVersion: string;
  osVersion: string;
  sandboxDir: string;
  trashDir: string;
  backupDir: string;
  logsDir?: string;
}

export interface AppSettings {
  theme: ThemeId;
  defaultSilent: boolean;
  autoScanJunk: boolean;
  includeSystem: boolean;
  scanDrives: boolean;
}
