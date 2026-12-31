import { useCallback, useEffect, useState } from "react";

export type Role = "Viewer" | "Operator" | "Administrator";
export interface Me { username: string; role: Role; directory: boolean; mfa: boolean; mfaRequired: boolean; recoveryCodes: number; limitedTo?: string[] | null }
export interface DirectoryStatus { connected: boolean; domain?: string; lastSyncAt?: string; lastError?: string }
export interface DirectorySettings {
  server: string; account: string; adminGroup?: string; operatorGroup?: string; viewerGroup?: string; syncMinutes: number;
  certificateExpiresAt: string; renewsAutomatically: boolean;
}
export interface DirectoryCertificate { name: string; issuer: string; thumbprint: string; sha1: string; expiresAt: string; trusted: boolean }
export interface DirectoryComputers {
  counts: Record<string, number>; total: number; page: number; pageSize: number;
  items: { id: string; name: string; container: string; osName?: string; lastLogonAt?: string; domainController: boolean; state: string; deviceId?: string }[];
}
export type DeviceStatus = "Pending" | "Active" | "Revoked";
export interface Count { name: string; count: number }
export interface AuditEntry { id: number; at: string; actor: string; action: string; target?: string; detail?: string; ip?: string }
export interface FleetDevice { id: string; hostname: string; online: boolean; restart: boolean; lowDisk: boolean; unpatched: boolean }
export interface DashboardData {
  fleet: FleetDevice[];
  total: number; online: number; offline: number; pending: number; missingAgents?: number | null; failedActions: number; failedInstalls: number; appRequests: number; jobApprovals: number; missingSecurity: number; restartPending: number; lowDisk: number;
  operatingSystems: Count[]; agentVersions: Count[]; activity: AuditEntry[];
}
export interface DeviceRow {
  id: string; hostname: string; status: DeviceStatus; online: boolean; platform: Platform; lastSeenAt?: string; osName?: string; osVersion?: string;
  loggedOnUser?: string; lastIp?: string; tags: string[]; agentVersion: string; agentUpdateError?: string; agentUpdateVersion?: string; lowestDiskFreePercent?: number; duplicate: boolean;
}
export interface DeviceList { total: number; page: number; pageSize: number; items: DeviceRow[] }
export interface Inventory {
  cpu?: string; cpuCores?: number; memoryBytes?: number; biosVersion?: string;
  disks: { name: string; label?: string; fileSystem?: string; sizeBytes: number; freeBytes: number }[];
  networks: { name: string; macAddress?: string; addresses: string[] }[];
  patches: { id: string; description?: string; installedOn?: string }[];
}
export interface DeviceDetail extends Omit<DeviceRow, "duplicate"> {
  enrolledAt: string; enrolledWith?: string; bootTime?: string; osBuild?: string; architecture?: string; domain?: string;
  manufacturer?: string; model?: string; serialNumber?: string; hardwareId?: string; inventoryAt?: string;
  duplicates: { id: string; hostname: string; enrolledAt: string; lastSeenAt?: string }[]; inventory?: Inventory;
  directory?: { name: string; container: string; enabled: boolean; lastLogonAt?: string; groups: string[] } | null;
  software: { name: string; version?: string; publisher?: string; installDate?: string }[];
}
export interface EnrollmentKey {
  id: string; name: string; maxUses?: number | null; useCount: number; requireApproval: boolean; approveFromDirectory: boolean; tags: string[];
  createdAt: string; createdBy: string; expiresAt?: string | null; revokedAt?: string;
}
export interface PackageOptions { architectures: string[]; agentVersion?: string }
export interface UserRow { id: string; username: string; role: Role; disabled: boolean; directory: boolean; mfa: boolean; createdAt: string; lastLoginAt?: string; scopeGroupIds?: string[] | null }

export type Platform = "Windows" | "Linux";
export type JobKind = "Question" | "Action" | "Deployment" | "Patching";
export type DetectionKind = "Program" | "File" | "Script";
export interface Detection { kind: DetectionKind; value: string; minimumVersion?: string }
export interface SoftwarePackage {
  id: string; platform: Platform; name: string; version: string; description: string; fileName?: string; fileSize: number; sha256?: string; canUninstall: boolean; successCodes: number[];
  installCommand?: string; uninstallCommand?: string; detection?: Detection | null; timeoutMinutes: number; updatedAt: string; updatedBy: string; openDeployments: number;
  offer: { offered: boolean; target?: Target | null; groups: string[]; approval: boolean };
}
export type RuleField = "Name" | "Platform" | "OperatingSystem" | "Tag" | "Domain" | "Location" | "DirectoryGroup" | "IpAddress" | "Software" | "Model";
export type RuleOperator = "Is" | "IsNot" | "Contains" | "NotContains";
export interface GroupRule { field: RuleField; operator: RuleOperator; value: string }
export interface DeviceGroup { id: string; name: string; description?: string; deviceIds: string[]; rules?: GroupRule[] | null; updatedAt: string; updatedBy: string; count: number }
export type Target = { all: true } | { groupId: string } | { deviceIds: string[] } | { rules: GroupRule[] };
export interface TargetPreview { text: string; count: number; online: number; outdated: number; sample: string[]; devices?: { id: string; hostname: string }[] | null }
export interface Script { id: string; builtIn: boolean; platform: Platform; name: string; description: string; body: string; timeoutSeconds: number; updatedAt?: string; updatedBy?: string }
export interface JobSummary { id: string; name: string; targetText: string; createdAt: string; createdBy: string; startsAt?: string; expiresAt: string; ongoing: boolean; endedAt?: string; endReason?: string; awaitingApproval: boolean; counts: Record<string, number> }
export interface JobList { total: number; page: number; pageSize: number; items: JobSummary[] }
export interface Settings { jobHistoryDays?: number | null; auditDays?: number | null; approvalDevices?: number | null; agentUpdates: boolean; agentPilotGroupId?: string | null; agentPilotDays: number }
export interface AgentStatus { version?: string; total: number; current: number; manual: number; updating: number; failed: { id: string; hostname: string; error: string; version: string }[] }
export interface AlertItem { id: string; kind: string; title: string; openedAt: string; closedAt?: string; mailedAt?: string; count: number; subjects: { deviceId?: string; text: string }[] }
export interface AlertRule { kind: string; on: boolean; value: number }
export interface AlertSettings { rules: AlertRule[]; mailError?: string; mail?: { server: string; port: number; encrypt: boolean; from: string; to: string[]; username?: string; hasPassword: boolean } }
export interface BackupStatus { backups: boolean; backupError?: string; folder: string; files: { name: string; size: number; at: string }[] }
export interface ReportTable { columns: string[]; total: number; rows: unknown[][] }
export interface DayFigures { day: string; devices: number; seen: number; scanned: number; unpatched: number; lowDisk: number; restartPending: number }
export interface WaitingJob { id: string; kind: JobKind; name: string; targetText: string; createdAt: string; createdBy: string; startsAt?: string; expiresAt: string; ongoing: boolean; devices: number }
export interface Job extends JobSummary { platform: Platform; openMinutes: number; approvedBy?: string; stopRequestedAt?: string; kind: JobKind; script?: string | null; timeoutSeconds: number; maxConcurrent?: number; stopAfterFailures?: number;
  packageId?: string; retries: number; retryMinutes: number; software?: { uninstall: boolean; fileName?: string; fileSize: number; command?: string } | null;
  patches?: { restart: RestartMode; noticeMinutes: number; updates: { id: string; title: string }[] } | null }
export interface JobResultRow {
  deviceId: string; hostname: string; status: string; finishedAt?: string; exitCode?: number; error?: string; durationMs?: number; output?: string; truncated?: boolean;
  note?: string; restartNeeded?: boolean; attempt?: number; notBefore?: string;
}
export interface JobDevices { total: number; page: number; pageSize: number; deviceIds: string[]; items: JobResultRow[] }
export interface Answers { total: number; items: { answer: string; count: number; deviceIds: string[] }[] }

export type RestartMode = "Never" | "WhenSignedOut" | "Always";
export interface PatchRing {
  id: string; name: string; enabled: boolean; target: Target; targetText: string; days: number[]; startMinute: number; durationMinutes: number; timeZone: string; restart: RestartMode; noticeMinutes: number;
  turnOffAutomatic: boolean; autoApprove: boolean; autoApproveLinux: boolean; promoteAfterDays?: number; catchUpDays?: number; maxConcurrent?: number; stopAfterFailures?: number;
  devices: number; linux: number; otherManager: number; outdated: number; missing: number; failed: number; restartPending: number; due: number; windowEnds?: string; nextWindow?: string;
}
export interface SystemUpdate {
  id: string; platform: Platform; title: string; kb?: string; category: string; severity?: string; sizeBytes: number; releasedAt?: string; firstSeenAt: string; optional: boolean; declined: boolean;
  missing: number; restart: number; installed: number; failed: number; approvals: { ringId: string; at: string; by: string }[];
}
export interface UpdateList { total: number; page: number; pageSize: number; items: SystemUpdate[] }
export interface UpdateDevice { deviceId: string; hostname: string; state: string; error?: string; installedAt?: string; ringId?: string }
export interface DeviceUpdates {
  patchScanAt?: string; patchError?: string; restartPending: boolean; patchManager?: string; updateServer?: string; manageUpdates: boolean; ring?: string;
  updates: { id: string; title: string; category: string; optional: boolean; declined: boolean; approved: boolean; state: string; error?: string }[];
}

export interface PortalRequest {
  id: string; deviceId: string; hostname: string; packageName: string; userName: string; reason?: string; state: "Waiting" | "Approved" | "Declined"; requestedAt: string;
  decidedAt?: string; decidedBy?: string; note?: string; jobId?: string; result?: string;
}
export interface PortalRequests { total: number; waiting: number; page: number; pageSize: number; items: PortalRequest[] }

export class ApiError extends Error {
  constructor(message: string, public status: number) { super(message); }
}

async function request(path: string, method: string, body?: unknown): Promise<Response> {
  let response: Response;
  try {
    response = await fetch("/api" + path, {
      method,
      headers: { "X-Beacon": "1", ...(body === undefined ? {} : { "Content-Type": "application/json" }) },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new ApiError("The server cannot be reached. Check your connection and try again.", 0);
  }
  if (response.ok) return response;
  if (response.status === 401 && !path.startsWith("/auth/")) window.dispatchEvent(new Event("signed-out"));
  const detail = await response.json().catch(() => null) as { error?: string } | null;
  throw new ApiError(detail?.error ?? {
    401: "Your session has ended. Sign in again.", 403: "Your role does not allow this.",
    404: "This item no longer exists.", 429: "Too many attempts. Wait a minute and try again.",
  }[response.status] ?? `The server returned an error (${response.status}).`, response.status);
}

export async function api<T = void>(path: string, method = "GET", body?: unknown): Promise<T> {
  const response = await request(path, method, body);
  return (response.status === 204 ? undefined : await response.json()) as T;
}

/** Sends a file with progress, which fetch cannot report. */
export function upload(file: File, progress: (sent: number) => void, signal: AbortSignal): Promise<{ sha256: string; size: number }> {
  return new Promise((resolve, reject) => {
    const x = new XMLHttpRequest();
    x.open("POST", "/api/software/files");
    x.setRequestHeader("X-Beacon", "1");
    x.upload.onprogress = e => progress(e.loaded);
    x.onload = () => {
      let body: { error?: string } = {};
      try { body = JSON.parse(x.responseText); } catch { /* Not every error has a body. */ }
      if (x.status === 401) window.dispatchEvent(new Event("signed-out"));
      if (x.status === 200) resolve(body as { sha256: string; size: number });
      else reject(new ApiError(body.error ?? `The upload failed (${x.status}).`, x.status));
    };
    x.onerror = () => reject(new ApiError("The upload was interrupted. Check the connection and choose the file again.", 0));
    x.onabort = () => reject(new ApiError("Cancelled.", 0));
    signal.addEventListener("abort", () => x.abort());
    x.send(file);
  });
}

export function save(content: Blob, name: string) {
  const url = URL.createObjectURL(content);
  Object.assign(document.createElement("a"), { href: url, download: name }).click();
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

export async function download(path: string, body: unknown, name: string) {
  const response = await request(path, "POST", body);
  try { save(await response.blob(), name); }
  catch { throw new ApiError("The download was interrupted. Its enrollment key was created, so revoke it and try again.", 0); }
}

/** Loads data and optionally refreshes it. Failed refreshes keep the last data on screen beside the error. */
export function useApi<T>(path: string, refreshSeconds = 0) {
  const [state, setState] = useState<{ path: string; data?: T; error?: string }>({ path });
  const [version, setVersion] = useState(0);
  useEffect(() => {
    let current = true;
    const load = () => api<T>(path).then(
      data => { if (current) setState({ path, data }); },
      (e: Error) => { if (current) setState(s => ({ path, data: s.path === path ? s.data : undefined, error: e.message })); });
    void load();
    const timer = refreshSeconds ? setInterval(() => { if (!document.hidden) void load(); }, refreshSeconds * 1000) : 0;
    // Hidden tabs are not refreshed, so catch up when someone looks at one again.
    const shown = () => { if (refreshSeconds && !document.hidden) void load(); };
    document.addEventListener("visibilitychange", shown);
    return () => { current = false; clearInterval(timer); document.removeEventListener("visibilitychange", shown); };
  }, [path, refreshSeconds, version]);
  const reload = useCallback(() => setVersion(v => v + 1), []);
  return { data: state.path === path ? state.data : undefined, error: state.error, reload };
}

export const when = (iso?: string) => iso ? new Date(iso).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" }) : "Never";
export function ago(iso?: string) {
  if (!iso) return "Never";
  const s = Math.max(0, (Date.now() - Date.parse(iso)) / 1000);
  if (s < 60) return "Just now";
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  return `${Math.floor(s / 86400)} d ago`;
}
export const bytes = (n: number) => n < 1024 ** 2 ? `${Math.max(1, Math.round(n / 1024))} KB` : n < 1024 ** 3 ? `${(n / 1024 ** 2).toFixed(1)} MB` : `${(n / 1024 ** 3).toFixed(2)} GB`;
export const size = (bytes?: number) => bytes === undefined ? "Unknown"
  : bytes >= 1e12 ? `${(bytes / 1024 ** 4).toFixed(1)} TB` : `${Math.round(bytes / 1024 ** 3).toLocaleString()} GB`;
