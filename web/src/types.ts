export type ThemeId = "slate" | "emerald" | "mono" | "light";
export type ViewId = "apps" | "junk" | "recovery" | "settings";

export interface AppItem {
  id: string;
  name: string;
  publisher: string;
  version: string;
  installDate: string;
  sizeKb: number;
  source: string; // Win32 / Store / Steam / Scoop / Chocolatey / Oculus / Orphan
  uninstallerKind: string;
  architecture: string;
  scope: string; // machine / user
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
  certPublisher: string;
  certValid: boolean | null;
  iconUrl: string;
}

export interface JunkItem {
  id: string;
  appId: string;
  appName: string;
  kind: string; // dir / file / regKey / regValue / startup / process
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
  ok: boolean;
  dryRun: boolean;
  restored: number;
  failed: number;
  summary: string;
  error: string;
  details: string[];
}

export interface ProgressEvent {
  channel: string; // scanApps / uninstall / scanJunk / cleanJunk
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
}

export interface AppSettings {
  theme: ThemeId;
  defaultSilent: boolean;
  autoScanJunk: boolean;
  includeSystem: boolean;
  scanDrives: boolean;
}
