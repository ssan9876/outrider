import { createContext, useEffect, useRef, useState, type FormEvent, type ReactNode } from "react";
import { ApiError, type AuditEntry } from "./api";

/** True for people who are limited to some device groups. The server enforces it; this only hides what would be refused. */
export const Limited = createContext(false);

export function PageHead({ title, note, children }: { title: string; note?: ReactNode; children?: ReactNode }) {
  useEffect(() => { document.title = `${title} - Outrider`; }, [title]);
  return <header className="page-head"><div><h1>{title}</h1>{note && <p className="muted">{note}</p>}</div><div className="actions">{children}</div></header>;
}

export const ErrorNote = ({ message }: { message?: string }) => message ? <p className="error" role="alert">{message}</p> : null;

export function Status({ status, online }: { status: string; online?: boolean }) {
  const [kind, text] = status === "Active" ? (online ? ["good", "Online"] : ["idle", "Offline"])
    : status === "Pending" ? ["warning", "Pending"] : ["critical", status];
  return <span className="status"><i className={`dot ${kind}`} aria-hidden="true" />{text}</span>;
}

export const Tags = ({ tags }: { tags: string[] }) => <>{tags.map(t => <span className="tag" key={t}>{t}</span>)}</>;

/** A form that shows its own errors and blocks double submission. */
export function Form({ submit, label, children, cancel, disabled }: { submit: (data: FormData) => Promise<unknown>; label: string; children: ReactNode; cancel?: () => void; disabled?: boolean }) {
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);
  async function onSubmit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    setBusy(true);
    setError(undefined);
    try { await submit(new FormData(e.currentTarget)); }
    catch (x) { setError(x instanceof ApiError || (x instanceof Error && x.constructor === Error) ? x.message : "Something went wrong. Try again."); }
    finally { setBusy(false); }
  }
  return <form onSubmit={onSubmit}>{children}<ErrorNote message={error} />
    <div className="form-actions">{cancel && <button type="button" onClick={cancel}>Cancel</button>}
      <button className="primary" disabled={busy || disabled}>{busy ? "Working…" : label}</button></div></form>;
}

export function Dialog({ title, close, children, wide }: { title: string; close: () => void; children: ReactNode; wide?: boolean }) {
  const ref = useRef<HTMLDialogElement>(null);
  useEffect(() => { ref.current?.showModal(); }, []);
  return <dialog ref={ref} className={wide ? "wide" : undefined} onCancel={e => { e.preventDefault(); close(); }} aria-label={title}><h2>{title}</h2>{children}</dialog>;
}

export const Field = ({ label, hint, children }: { label: string; hint?: string; children: ReactNode }) =>
  <label className="field"><span>{label}</span>{children}{hint && <small className="muted">{hint}</small>}</label>;

export function Pager({ page, total, size, go }: { page: number; total: number; size: number; go: (page: number) => void }) {
  const pages = Math.max(1, Math.ceil(total / size));
  return pages > 1 ? <div className="pager"><button disabled={page <= 1} onClick={() => go(page - 1)}>Previous</button>
    <span>Page {page} of {pages}</span><button disabled={page >= pages} onClick={() => go(page + 1)}>Next</button></div> : null;
}

const actions: Record<string, string> = {
  "device.enrolled": "Device enrolled", "device.enroll-rejected": "Enrollment rejected", "device.approved": "Device approved",
  "device.revoked": "Device revoked", "device.merged": "Device records merged", "device.deleted": "Device deleted", "device.tags-changed": "Tags changed",
  "device.certificate-renewed": "Certificate renewed", "enrollment-key.created": "Enrollment key created",
  "enrollment-key.revoked": "Enrollment key revoked", "user.login": "Signed in", "user.login-failed": "Sign-in failed",
  "user.locked": "Account locked", "user.created": "User created", "user.updated": "User updated",
  "user.password-changed": "Password changed", "user.mfa-enabled": "Authenticator app set up", "user.mfa-removed": "Authenticator app removed", "user.mfa-reset": "Authenticator app reset",
  "user.mfa-failed": "Wrong sign-in code", "user.recovery-codes": "New recovery codes", "user.recovery-code-used": "Recovery code used", "setup.completed": "Setup completed",
  "user.access-removed": "Access removed", "directory.connected": "Domain settings saved", "directory.disconnected": "Domain disconnected",
  "question.asked": "Question asked", "question.cancelled": "Question stopped", "action.started": "Action started", "action.cancelled": "Action stopped",
  "action.stopped": "Action stopped by its limit", "group.created": "Group created", "group.updated": "Group changed", "group.deleted": "Group deleted",
  "script.created": "Script created", "script.updated": "Script changed", "script.deleted": "Script deleted",
  "software.created": "Software added", "software.updated": "Software changed", "software.deleted": "Software deleted",
  "software.offered": "Software offered", "software.offer-ended": "Offer ended", "portal.requested": "App requested", "portal.installed": "App installed by its user",
  "portal.approved": "App request approved", "portal.declined": "App request declined",
  "patching.started": "Updates started", "patching.cancelled": "Updates stopped", "patching.stopped": "Updates stopped by the limit", "patching.scan": "Update check started",
  "update.approved": "Update approved", "update.approval-removed": "Approval removed", "update.declined": "Update declined", "update.restored": "Update restored",
  "ring.created": "Ring created", "ring.updated": "Ring changed", "ring.deleted": "Ring deleted",
  "device.agent-updated": "Agent updated", "device.agent-update-failed": "Agent update failed", "agents.retry": "Agent updates tried again",
  "alerts.settings": "Alert settings changed", "report.downloaded": "Report downloaded", "backup.started": "Backup started",
  "action.ended": "Running scripts ended", "approval.requested": "Approval requested", "approval.given": "Job approved", "settings.updated": "Settings changed",
  "deployment.started": "Deployment started", "deployment.cancelled": "Deployment stopped", "deployment.stopped": "Deployment stopped by its limit",
};
export const actionName = (entry: Pick<AuditEntry, "action">) => actions[entry.action] ?? entry.action;
