import { useCallback, useEffect, useState } from "react";

export type Role = "Viewer" | "Operator" | "Administrator";
export interface Me { username: string; role: Role }
export type DeviceStatus = "Pending" | "Active" | "Revoked";
export interface Count { name: string; count: number }
export interface AuditEntry { id: number; at: string; actor: string; action: string; target?: string; detail?: string; ip?: string }
export interface DashboardData {
  total: number; online: number; offline: number; pending: number; lowDisk: number;
  operatingSystems: Count[]; agentVersions: Count[]; activity: AuditEntry[];
}
export interface DeviceRow {
  id: string; hostname: string; status: DeviceStatus; online: boolean; lastSeenAt?: string; osName?: string; osVersion?: string;
  loggedOnUser?: string; lastIp?: string; tags: string[]; agentVersion: string; lowestDiskFreePercent?: number; duplicate: boolean;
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
  software: { name: string; version?: string; publisher?: string; installDate?: string }[];
}
export interface EnrollmentKey {
  id: string; name: string; maxUses: number; useCount: number; requireApproval: boolean; tags: string[];
  createdAt: string; createdBy: string; expiresAt: string; revokedAt?: string;
}
export interface PackageOptions { architectures: string[]; agentVersion?: string }
export interface UserRow { id: string; username: string; role: Role; disabled: boolean; createdAt: string; lastLoginAt?: string }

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
    return () => { current = false; clearInterval(timer); };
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
export const size = (bytes?: number) => bytes === undefined ? "Unknown"
  : bytes >= 1e12 ? `${(bytes / 1024 ** 4).toFixed(1)} TB` : `${Math.round(bytes / 1024 ** 3).toLocaleString()} GB`;
