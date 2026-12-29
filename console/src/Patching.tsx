import { useContext, useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router";
import { ago, api, bytes, useApi, when, type DeviceUpdates, type PatchRing, type RestartMode, type Role, type Target, type UpdateDevice, type SystemUpdate, type UpdateList } from "./api";
import { JobTable } from "./Jobs";
import { devices, PreviewNote, TargetPicker, usePreview } from "./Targets";
import { Dialog, ErrorNote, Field, Form, Limited, PageHead, Pager } from "./ui";

const tabs = [["updates", "Updates"], ["rings", "Rings"], ["history", "History"]] as const;
const dayNames = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
const week = [1, 2, 3, 4, 5, 6, 0];
const categories: Record<string, string> = { Rollup: "Update rollup", Feature: "Feature update" };
const states: Record<string, [string, string]> = { Missing: ["warning", "Missing"], RestartNeeded: ["active", "Needs a restart"], Installed: ["good", "Installed"] };
const State = ({ state, failed }: { state: string; failed: boolean }) =>
  <span className="status"><i className={`dot ${failed ? "critical" : states[state][0]}`} aria-hidden="true" />{failed ? "Failed" : states[state][1]}</span>;
const updates = (n: number) => `${n.toLocaleString()} ${n === 1 ? "update" : "updates"}`;
const time = (minute: number) => `${String(Math.floor(minute / 60)).padStart(2, "0")}:${String(minute % 60).padStart(2, "0")}`;
const clock = (minute: number) => new Date(2000, 0, 1, 0, minute).toLocaleTimeString(undefined, { timeStyle: "short" });
const hours = (n: number) => `${n} ${n === 1 ? "hour" : "hours"}`;

export function PatchingPage({ role }: { role: Role }) {
  const [params, setParams] = useSearchParams();
  const tab = tabs.find(t => t[0] === params.get("tab"))?.[0] ?? "updates";
  const rings = useApi<PatchRing[]>("/patching/rings", 15);
  const [editing, setEditing] = useState<PatchRing | "new">();
  const [scanning, setScanning] = useState(false);
  const admin = role === "Administrator", operator = role !== "Viewer", limited = useContext(Limited);
  return <>
    <PageHead title="Patching" note="Decide which Windows and Linux updates are installed, on which devices and when. Devices download them from Microsoft, their Linux package sources or your own update server.">
      {operator && <button onClick={() => setScanning(true)}>Check for updates</button>}
      {admin && tab === "rings" && <button className="primary" onClick={() => setEditing("new")}>New ring</button>}</PageHead>
    <div className="tabs" role="tablist">{tabs.map(([key, label]) => <button key={key} role="tab" aria-selected={tab === key} onClick={() => setParams({ tab: key }, { replace: true })}>{label}</button>)}</div>
    <ErrorNote message={rings.error} />
    {rings.data?.length === 0 && tab !== "history" && <section className="panel empty"><h2>No rings yet</h2>
      <p>A ring is a group of devices that receive updates together, in their own maintenance window. Start with a few test devices, then add a second ring for the rest.
        Until a device is in a ring, Outrider only shows what it is missing.</p>
      {admin && tab === "updates" && <button className="primary" onClick={() => { setParams({ tab: "rings" }); setEditing("new"); }}>Create the first ring</button>}</section>}
    {tab === "updates" && rings.data && <Updates rings={rings.data} operator={operator && !limited} changed={rings.reload} />}
    {tab === "rings" && rings.data && <Rings rings={rings.data} admin={admin} operator={operator && !limited} edit={setEditing} changed={rings.reload} />}
    {tab === "history" && <JobTable kind="Patching" />}
    {editing && <RingDialog ring={editing === "new" ? undefined : editing} first={rings.data?.length === 0} close={() => setEditing(undefined)} done={() => { setEditing(undefined); rings.reload(); }} />}
    {scanning && <ScanDialog close={() => setScanning(false)} />}
  </>;
}

// ---- Updates ----

function Updates({ rings, operator, changed }: { rings: PatchRing[]; operator: boolean; changed: () => void }) {
  const [show, setShow] = useState("missing");
  const [platform, setPlatform] = useState("");
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(1);
  const [picked, setPicked] = useState<string[]>([]);
  const [ring, setRing] = useState("");
  const [shown, setShown] = useState<SystemUpdate>();
  const [declining, setDeclining] = useState(false);
  const [problem, setProblem] = useState<string>();
  const { data, error, reload } = useApi<UpdateList>(`/patching/updates?${new URLSearchParams({ show, search, page: String(page), ...(platform && { platform }) })}`, 15);
  const chosen = data?.items.filter(u => picked.includes(u.id)).map(u => u.id) ?? [];
  const target = rings.find(r => r.id === ring) ?? rings[0];
  const reset = () => { setPage(1); setPicked([]); };
  const act = (path: string, body: object) => api(path, "POST", body).then(() => { setProblem(undefined); setPicked([]); reload(); changed(); }, (e: Error) => setProblem(e.message));
  const approve = (approved: boolean) => act("/patching/approvals", { updateIds: chosen, ringId: target.id, approved });
  const all = data?.items.length ? chosen.length === data.items.length : false;
  return <>
    <div className="filters"><input type="search" aria-label="Find updates" placeholder="Find by title, KB or notice" value={search} onChange={e => { setSearch(e.target.value); reset(); }} />
      <select aria-label="Show" value={show} onChange={e => { setShow(e.target.value); reset(); }}><option value="missing">Missing somewhere</option><option value="all">All</option><option value="declined">Declined</option></select>
      <select aria-label="System" value={platform} onChange={e => { setPlatform(e.target.value); reset(); }}><option value="">Every system</option><option>Windows</option><option>Linux</option></select>
      {operator && (show === "declined" ? <button disabled={!chosen.length} onClick={() => act("/patching/declines", { updateIds: chosen, declined: false })}>Restore</button> : <>
        {target && <><select aria-label="Ring" value={target.id} onChange={e => setRing(e.target.value)}>{rings.map(r => <option key={r.id} value={r.id}>{r.name}</option>)}</select>
          <button className="primary" disabled={!chosen.length} onClick={() => approve(true)}>Approve for ring</button><button disabled={!chosen.length} onClick={() => approve(false)}>Remove approval</button></>}
        <button disabled={!chosen.length} onClick={() => setDeclining(true)}>Decline</button></>)}</div>
    <ErrorNote message={problem ?? error} />
    {data && (data.items.length === 0 ? <section className="panel empty"><p>{show === "missing" && !search ? "No device reports a missing update. Devices look for updates every six hours." : "No updates match."}</p></section> :
      <div className="table-wrap"><table><thead><tr>{operator && <th><input type="checkbox" aria-label="Select all on this page" checked={all} onChange={() => setPicked(all ? [] : data.items.map(u => u.id))} /></th>}
        <th>Update</th><th>Type</th><th>Released</th><th>Devices</th><th>Approved for</th></tr></thead>
        <tbody>{data.items.map(u => <tr key={u.id}>
          {operator && <td className="tick"><input type="checkbox" aria-label={`Select ${u.title}`} checked={picked.includes(u.id)} onChange={e => setPicked(e.target.checked ? [...picked, u.id] : picked.filter(x => x !== u.id))} /></td>}
          <td className="wrap">{u.title}{u.optional && <span className="tag warn" title="Windows does not offer this by itself. Previews are of this kind.">Optional</span>}{u.platform === "Linux" && u.kb && <><br /><span className="muted">{u.kb}</span></>}</td>
          <td>{categories[u.category] ?? u.category}{u.severity && <><br /><span className="muted">{u.severity}</span></>}</td><td title={when(u.releasedAt)}>{u.releasedAt && new Date(u.releasedAt).toLocaleDateString(undefined, { dateStyle: "medium", timeZone: "UTC" })}</td>
          <td><button className="quiet" onClick={() => setShown(u)}>{[u.missing && `${u.missing.toLocaleString()} missing`, u.failed && `${u.failed.toLocaleString()} failed`, u.restart && `${u.restart.toLocaleString()} to restart`, u.installed && `${u.installed.toLocaleString()} installed`].filter(Boolean).join(", ") || "None"}</button></td>
          <td>{rings.filter(r => u.approvals.some(a => a.ringId === r.id)).map(r => { const a = u.approvals.find(x => x.ringId === r.id)!; return <span className="tag" key={r.id} title={`${when(a.at)} by ${a.by}`}>{r.name}</span>; })}
            {!u.approvals.length && <span className="muted">{u.declined ? "Declined" : "Nobody yet"}</span>}</td></tr>)}</tbody></table></div>)}
    {data && <Pager page={page} total={data.total} size={data.pageSize} go={p => { setPage(p); setPicked([]); }} />}
    {shown && <UpdateDialog update={shown} rings={rings} close={() => setShown(undefined)} />}
    {declining && <Dialog title={`Decline ${updates(chosen.length)}?`} close={() => setDeclining(false)}><p>Declined updates are never installed by Outrider, and they no longer count as missing. Existing approvals are removed. You can restore them later.</p>
      <Form label="Decline" cancel={() => setDeclining(false)} submit={async () => { await act("/patching/declines", { updateIds: chosen, declined: true }); setDeclining(false); }}>{null}</Form></Dialog>}
  </>;
}

function UpdateDialog({ update, rings, close }: { update: SystemUpdate; rings: PatchRing[]; close: () => void }) {
  const { data, error } = useApi<UpdateDevice[]>(`/patching/updates/${update.id}/devices`);
  return <Dialog wide title={update.title} close={close}><ErrorNote message={error} />
    <p className="muted">{update.sizeBytes > 0 && (update.platform === "Linux" ? `${bytes(update.sizeBytes)} on the device that reported it first. ` : `Up to ${bytes(update.sizeBytes)}; Windows usually downloads much less. `)}First seen {ago(update.firstSeenAt).toLowerCase()}.
      {update.kb && update.platform === "Linux" && ` Notice: ${update.kb}.`}
      {update.kb && update.platform === "Windows" && <> <a href={`https://support.microsoft.com/help/${update.kb.slice(2)}`} target="_blank" rel="noreferrer">About {update.kb}</a></>}</p>
    {data && (data.length === 0 ? <p className="muted">No active device is missing it.</p> : <div className="table-wrap tall"><table><thead><tr><th>Device</th><th>Ring</th><th>State</th></tr></thead>
      <tbody>{data.map(d => <tr key={d.deviceId}><td><Link to={`/devices/${d.deviceId}`}>{d.hostname}</Link></td><td>{rings.find(r => r.id === d.ringId)?.name ?? <span className="muted">None</span>}</td>
        <td className="wrap"><State state={d.state} failed={!!d.error} />{d.error && <div className="muted">{d.error}</div>}</td></tr>)}</tbody></table></div>)}
    <div className="form-actions"><button onClick={close}>Close</button></div></Dialog>;
}

interface Started { id: string; jobs: number }
/** Windows and Linux devices get a run each, so the history shows both. */
const shown = (started: Started) => started.jobs > 1 ? "/patching?tab=history" : `/patch-runs/${started.id}`;

function ScanDialog({ close }: { close: () => void }) {
  const [target, setTarget] = useState<Target>();
  const preview = usePreview(target, "patches");
  const navigate = useNavigate();
  const count = preview.data?.count ?? 0;
  return <Dialog wide title="Check for updates" close={close}><p>Devices look for updates every six hours. This asks them to look now. It installs nothing.</p>
    <Form label={count ? `Check ${devices(count)}` : "Check"} cancel={close} disabled={!count} submit={async () => navigate(shown(await api<Started>("/patching/scan", "POST", { target, expectedDevices: count })))}>
      <TargetPicker groups change={setTarget} /><PreviewNote preview={preview} needs="patches" /></Form></Dialog>;
}

// ---- Rings ----

const restartText: Record<RestartMode, string> = { Never: "Never restarts devices", WhenSignedOut: "Restarts a device only while nobody is signed in", Always: "Restarts devices" };

function Rings({ rings, admin, operator, edit, changed }: { rings: PatchRing[]; admin: boolean; operator: boolean; edit: (ring: PatchRing) => void; changed: () => void }) {
  const [running, setRunning] = useState<PatchRing>();
  const [deleting, setDeleting] = useState<PatchRing>();
  const [problem, setProblem] = useState<string>();
  const navigate = useNavigate();
  const move = (ring: PatchRing, up: boolean) => api(`/patching/rings/${ring.id}/move`, "POST", { up }).then(changed, (e: Error) => setProblem(e.message));
  return <><ErrorNote message={problem} />
    {rings.length > 1 && <p className="muted">A device that matches several rings belongs to the first of them.</p>}
    {rings.map((r, i) => <section className="panel" key={r.id}>
      <div className="page-head"><div><h2>{i + 1}. {r.name}{!r.enabled && <span className="tag warn">Paused</span>}</h2><p className="muted">{r.targetText}</p></div>
        <div className="actions">{operator && <button disabled={!r.due} onClick={() => setRunning(r)}>Install now</button>}
          {admin && <>{rings.length > 1 && <><button aria-label={`Move ${r.name} up`} disabled={i === 0} onClick={() => move(r, true)}>↑</button><button aria-label={`Move ${r.name} down`} disabled={i === rings.length - 1} onClick={() => move(r, false)}>↓</button></>}
            <button onClick={() => edit(r)}>Edit</button><button onClick={() => setDeleting(r)}>Delete</button></>}</div></div>
      <div className="counts small"><div><strong>{r.devices.toLocaleString()}</strong>Devices{r.linux > 0 && `, ${r.linux.toLocaleString()} with Linux`}</div><div><strong>{r.missing.toLocaleString()}</strong>Missing approved updates</div>
        <div><strong>{r.failed.toLocaleString()}</strong>With failures</div><div><strong>{r.restartPending.toLocaleString()}</strong>Waiting for a restart</div></div>
      <ul className="plain"><li>{r.days.length === 7 ? "Every day" : week.filter(d => r.days.includes(d)).map(d => dayNames[d]).join(", ")} at {clock(r.startMinute)} for {hours(r.durationMinutes / 60)} ({r.timeZone}).{" "}
        {r.windowEnds ? <strong>Open now until {when(r.windowEnds)}.</strong> : r.nextWindow && <>Next: {when(r.nextWindow)}, your time.</>}</li>
        <li>{restartText[r.restart]}{r.restart !== "Never" && `, inside the window${r.restart === "Always" ? `, after a warning of ${r.noticeMinutes} minutes to signed-in people` : ""}`}.</li>
        {r.autoApprove && <li>New security and critical updates are approved without asking.</li>}
        {r.autoApproveLinux && <li>All other new Linux updates are approved without asking.</li>}
        {r.promoteAfterDays && i > 0 && <li>Takes over updates from {rings[i - 1].name} after {r.promoteAfterDays} {r.promoteAfterDays === 1 ? "day" : "days"} if they worked there and failed nowhere.</li>}
        {r.catchUpDays && <li>Devices still missing an update {r.catchUpDays} {r.catchUpDays === 1 ? "day" : "days"} after approval get it outside the window, without a forced restart.</li>}
        <li>{r.turnOffAutomatic ? "The system's own automatic updates are off on these devices." : "The system may also install updates by itself on these devices."}</li></ul>
      {r.otherManager > 0 && <p className="notice">{devices(r.otherManager)} {r.otherManager === 1 ? "is" : "are"} managed by another product, such as Configuration Manager, and {r.otherManager === 1 ? "is" : "are"} left alone.</p>}
      {r.outdated > 0 && <p className="notice">{devices(r.outdated)} {r.outdated === 1 ? "has" : "have"} an agent older than 0.6 (0.10 on Linux), which cannot install updates. Update the agent there first.</p>}</section>)}
    {running && <Dialog title={`Install on ${devices(running.due)} now?`} close={() => setRunning(undefined)}>
      <p>These devices of <strong>{running.name}</strong> download and install the updates approved for the ring, without waiting for the maintenance window.</p>
      <p>{running.restart === "Never" ? "They are not restarted, so some updates take effect only when someone restarts them."
        : running.restart === "Always" ? <strong>They restart when needed, {running.noticeMinutes} minutes after a warning to anyone signed in. Servers restart too.</strong> : "They restart if needed, but only while nobody is signed in."}</p>
      <Form label={`Install on ${devices(running.due)}`} cancel={() => { setRunning(undefined); changed(); }} submit={async f =>
        navigate(shown(await api<Started>(`/patching/rings/${running.id}/run`, "POST", { hours: Number(f.get("hours")), expectedDevices: running.due })))}>
        <Field label="Allowed time" hint="No installation or restart begins after this."><select name="hours" defaultValue={4}>{[1, 2, 4, 8, 24].map(h => <option key={h} value={h}>{hours(h)}</option>)}</select></Field></Form></Dialog>}
    {deleting && <Dialog title={`Delete ${deleting.name}?`} close={() => setDeleting(undefined)}><p>Its approvals are removed and its devices move to the next ring they match. Devices without a ring get their earlier setting for automatic updates back at the next check-in. Installations already started will finish.</p>
      <Form label="Delete ring" cancel={() => setDeleting(undefined)} submit={async () => { await api(`/patching/rings/${deleting.id}`, "DELETE"); setDeleting(undefined); changed(); }}>{null}</Form></Dialog>}
  </>;
}

function RingDialog({ ring, first, close, done }: { ring?: PatchRing; first: boolean; close: () => void; done: () => void }) {
  const [target, setTarget] = useState<Target | undefined>(ring?.target);
  const [days, setDays] = useState(ring?.days ?? [2, 3, 4]);
  const [restart, setRestart] = useState<RestartMode>(ring?.restart ?? "WhenSignedOut");
  const preview = usePreview(target, "patches");
  const zone = ring?.timeZone ?? Intl.DateTimeFormat().resolvedOptions().timeZone;
  const zones = [...new Set([zone, ...Intl.supportedValuesOf("timeZone")])];
  return <Dialog wide title={ring ? `Edit ${ring.name}` : "New ring"} close={close}>
    <Form label={ring ? "Save ring" : "Create ring"} cancel={close} disabled={!target || !days.length} submit={async f => {
      const number = (name: string) => f.get(name) ? Number(f.get(name)) : undefined;
      const [h, m] = String(f.get("start")).split(":").map(Number);
      await api(ring ? `/patching/rings/${ring.id}` : "/patching/rings", ring ? "PUT" : "POST", {
        name: f.get("name"), enabled: f.has("enabled"), target, days, startMinute: h * 60 + m, durationMinutes: number("hours")! * 60, timeZone: f.get("zone"), restart, noticeMinutes: number("notice") ?? 15,
        turnOffAutomatic: f.has("off"), autoApprove: f.has("auto"), autoApproveLinux: f.has("autoLinux"), promoteAfterDays: number("promote"), catchUpDays: number("catchUp"), maxConcurrent: number("maxConcurrent"), stopAfterFailures: number("stopAfterFailures"),
      });
      done();
    }}>
      <Field label="Name"><input name="name" required maxLength={100} defaultValue={ring?.name ?? (first ? "Test devices" : "")} autoFocus /></Field>
      <h2>Devices</h2><TargetPicker groups start={ring?.target} change={setTarget} /><PreviewNote preview={preview} needs="patches" />
      <h2 className="after">Maintenance window</h2>
      <div className="choices" role="group" aria-label="Days">{week.map(d => <label className="check" key={d}><input type="checkbox" checked={days.includes(d)} onChange={e => setDays(e.target.checked ? [...days, d] : days.filter(x => x !== d))} />{dayNames[d]}</label>)}</div>
      <div className="pair"><Field label="Opens at"><input type="time" name="start" required defaultValue={time(ring?.startMinute ?? 120)} /></Field>
        <Field label="Stays open for"><select name="hours" defaultValue={(ring?.durationMinutes ?? 240) / 60}>{[1, 2, 3, 4, 6, 8, 12, 24].map(h => <option key={h} value={h}>{hours(h)}</option>)}</select></Field></div>
      <Field label="Time zone"><select name="zone" defaultValue={zone}>{zones.map(z => <option key={z}>{z}</option>)}</select></Field>
      <div className="pair"><Field label="When a restart is needed" hint="A restart only begins inside the window."><select value={restart} onChange={e => setRestart(e.target.value as RestartMode)}>
        <option value="WhenSignedOut">Restart if nobody is signed in</option><option value="Always">Always restart, with a warning</option><option value="Never">Never restart</option></select></Field>
        {restart === "Always" && <Field label="Warn signed-in people (minutes)" hint="Unsaved work is lost after this."><input name="notice" type="number" required min={1} max={240} defaultValue={ring?.noticeMinutes ?? 15} /></Field>}</div>
      <Field label="Overdue devices (days)" hint="Devices still missing an update this long after approval, such as laptops that are off at night, get it whenever they are online. They are never forced to restart. Leave empty to wait for the window.">
        <input name="catchUp" type="number" min={1} max={90} defaultValue={ring?.catchUpDays ?? (ring ? undefined : 7)} /></Field>
      <h2>Approval</h2>
      <label className="check"><input type="checkbox" name="auto" defaultChecked={ring?.autoApprove} />Approve new security and critical updates without asking</label>
      <label className="check"><input type="checkbox" name="autoLinux" defaultChecked={ring?.autoApproveLinux} />Approve all other new Linux updates without asking</label>
      <p className="muted">Linux distributions publish updates almost daily, often dozens at once. Approving them by hand is a lot of work.</p>
      {!first && <Field label="Take over updates from the ring before (days)" hint="Approves an update here this many days after the ring before, if it worked there and failed nowhere. Leave empty to approve by hand."><input name="promote" type="number" min={1} max={90} defaultValue={ring?.promoteAfterDays} /></Field>}
      <h2>Control</h2>
      <label className="check"><input type="checkbox" name="off" defaultChecked={ring?.turnOffAutomatic ?? true} />Turn off the system's own automatic updates on these devices</label>
      <p className="muted">Otherwise Windows, unattended-upgrades or dnf-automatic also install updates that are not approved. The earlier setting returns when a device leaves the ring, the agent is removed, or the server is silent for 30 days. Malware definitions and Snap packages are not affected.</p>
      <div className="pair"><Field label="Devices at the same time" hint="Leave empty for no limit"><input name="maxConcurrent" type="number" min={1} max={10000} defaultValue={ring ? ring.maxConcurrent : 100} /></Field>
        <Field label="Stop after this many failed devices" hint="Leave empty to continue regardless"><input name="stopAfterFailures" type="number" min={1} max={10000} defaultValue={ring?.stopAfterFailures} /></Field></div>
      <label className="check"><input type="checkbox" name="enabled" defaultChecked={ring?.enabled ?? true} />Active</label>
    </Form></Dialog>;
}

/** What one device is missing, for its own page. */
export function DevicePatches({ id }: { id: string }) {
  const { data, error } = useApi<DeviceUpdates>(`/devices/${id}/updates`, 30);
  if (!data) return <ErrorNote message={error} />;
  return <><ErrorNote message={error} />
    {data.patchManager && <p className="notice">{data.patchManager} manages updates on this device, so Outrider leaves them alone.</p>}
    {data.patchError && <p className="notice">The last scan had a problem. {data.patchError}</p>}
    {data.restartPending && <p className="notice">This device needs a restart to finish installing updates.</p>}
    <p className="muted">{data.patchScanAt ? `Last scan ${ago(data.patchScanAt).toLowerCase()}` : "Not scanned yet"}. {data.ring ? `Ring: ${data.ring}.` : "Not in a ring."}
      {data.updateServer && ` Uses the update server ${data.updateServer}.`}{data.manageUpdates && " The system's own automatic updates are turned off."}</p>
    {data.patchScanAt && (data.updates.length === 0 ? <section className="panel empty"><p>No updates are missing.</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Update</th><th>Type</th><th>State</th></tr></thead><tbody>{data.updates.map(u => <tr key={u.id}><td className="wrap">{u.title}</td><td>{categories[u.category] ?? u.category}</td>
        <td className="wrap"><State state={u.state} failed={!!u.error} />{u.state === "Missing" && <span className="muted">{u.declined ? "Declined" : u.approved ? "Approved" : "Not approved"}</span>}{u.error && <div className="muted">{u.error}</div>}</td></tr>)}</tbody></table></div>)}</>;
}
