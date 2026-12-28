import { useContext, useEffect, useState } from "react";
import { Link, useLocation, useNavigate, useParams, useSearchParams } from "react-router";
import { ago, api, bytes, useApi, when, type Answers, type Job, type JobDevices, type JobKind, type JobList, type JobResultRow, type JobSummary, type Platform, type Role, type Script, type Target, type WaitingJob } from "./api";
import { devices, NewGroup, PreviewNote, TargetPicker, usePreview } from "./Targets";
import { Dialog, ErrorNote, Field, Form, Limited, PageHead, Pager } from "./ui";

const statuses: Record<string, [dot: string, label: string, question?: string]> = {
  Succeeded: ["good", "Succeeded", "Answered"], Failed: ["critical", "Failed"], NoResult: ["warning", "No result"], Running: ["active", "Running"],
  Sent: ["active", "Sent"], Waiting: ["idle", "Waiting"], Expired: ["idle", "Not reached in time"], Cancelled: ["idle", "Cancelled"],
};
const statusText = (status: string, question: boolean) => (question ? statuses[status]?.[2] : undefined) ?? statuses[status]?.[1] ?? status;
const JobStatus = ({ status, question = false }: { status: string; question?: boolean }) =>
  <span className="status"><i className={`dot ${statuses[status]?.[0]}`} aria-hidden="true" />{statusText(status, question)}</span>;

const open = (counts: Record<string, number>) => (counts.Waiting ?? 0) + (counts.Sent ?? 0) + (counts.Running ?? 0);
const total = (counts: Record<string, number>) => Object.values(counts).reduce((a, b) => a + b, 0);
const progress = (j: JobSummary): string => j.endedAt ? j.endReason ?? "Stopped" : j.awaitingApproval ? (Date.parse(j.expiresAt) < Date.now() ? "Not approved in time" : "Waiting for approval") : scheduled(j) ? `Starts ${when(j.startsAt)}` : open(j.counts) === 0 ? (watching(j) ? "Watching for new devices" : "Finished")
  : Date.parse(j.expiresAt) < Date.now() ? "Waiting for last results" : "In progress";
const scheduled = (j: JobSummary) => !j.endedAt && !!j.startsAt && Date.parse(j.startsAt) > Date.now();
const watching = (j: JobSummary) => !j.endedAt && j.ongoing && Date.parse(j.expiresAt) > Date.now();
const base = (kind: JobKind) => kind === "Question" ? "/questions" : kind === "Action" ? "/actions" : kind === "Patching" ? "/patch-runs" : "/deployments";
const home = (kind: JobKind): [string, string] => kind === "Question" ? ["/questions", "Questions"] : kind === "Action" ? ["/actions", "Actions"] : kind === "Patching" ? ["/patching?tab=history", "Patching history"] : ["/software?tab=deployments", "Deployments"];
const Back = ({ kind }: { kind: JobKind }) => <Link className="back" to={home(kind)[0]}>{home(kind)[1]}</Link>;
const duration = (ms: number) => ms < 1000 ? "Under 1 s" : ms < 120_000 ? `${Math.round(ms / 1000)} s` : `${Math.round(ms / 60_000)} min`;

export function Jobs({ kind, role }: { kind: JobKind; role: Role }) {
  const question = kind === "Question", operator = role !== "Viewer";
  return <>
    <PageHead title={question ? "Questions" : "Actions"} note={question ? "Ask devices something and see the answers arrive. Questions change nothing on a device."
      : "Run a script on chosen devices. Each device runs one action at a time."}>
      {operator && <Link className="button primary" to={`${base(kind)}/new`}>{question ? "Ask a question" : "New action"}</Link>}</PageHead>
    <JobTable kind={kind} />
  </>;
}

export function JobTable({ kind }: { kind: JobKind }) {
  const [params, setParams] = useSearchParams();
  const page = Math.max(1, Number(params.get("page")) || 1);
  const question = kind === "Question";
  const { data, error } = useApi<JobList>(`/jobs?kind=${kind}&page=${page}`, 10);
  return <>
    <ErrorNote message={error} />
    {data && (data.items.length === 0 ? <section className="panel empty"><p>{question ? "No questions asked yet." : kind === "Action" ? "No actions started yet." : kind === "Patching" ? "Nothing installed yet. Installations appear here when a maintenance window opens." : "Nothing deployed yet. Choose Deploy beside something in the library."}</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Name</th><th>For</th><th>State</th><th>{question ? "Answered" : "Succeeded"}</th><th>Failed</th><th>Started</th></tr></thead>
        <tbody>{data.items.map(j => <tr key={j.id}><td><Link to={`${base(kind)}/${j.id}`}>{j.name}</Link></td><td className="wrap">{j.targetText}</td><td className="wrap">{progress(j)}</td>
          <td>{(j.counts.Succeeded ?? 0).toLocaleString()} of {total(j.counts).toLocaleString()}</td>
          <td>{((j.counts.Failed ?? 0) + (j.counts.NoResult ?? 0)).toLocaleString()}</td><td title={when(j.createdAt)}>{ago(j.createdAt)} by {j.createdBy}</td></tr>)}</tbody></table></div>)}
    {data && <Pager page={page} total={data.total} size={data.pageSize} go={p => setParams(old => { old.set("page", String(p)); return old; }, { replace: true })} />}
  </>;
}

/** Jobs that need a second administrator. */
export function Approvals() {
  const { data, error } = useApi<WaitingJob[]>("/approvals", 10);
  return <><PageHead title="Jobs to approve" note="These affect many devices, so an administrator other than the one who started them has to agree." /><ErrorNote message={error} />
    {data && (data.length === 0 ? <section className="panel empty"><p>Nothing is waiting for approval.</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Name</th><th>For</th><th>Devices</th><th>Requested</th><th>Approve before</th></tr></thead>
        <tbody>{data.map(j => <tr key={j.id}><td><Link to={`${base(j.kind)}/${j.id}`}>{j.name}</Link></td><td className="wrap">{j.targetText}</td><td>{j.devices.toLocaleString()}{j.ongoing && " and later ones"}</td>
          <td>{ago(j.createdAt)} by {j.createdBy}</td><td>{when(j.expiresAt)}</td></tr>)}</tbody></table></div>)}</>;
}

// ---- Starting ----

const lifetimes: [minutes: number, label: string][] = [[60, "1 hour"], [480, "8 hours"], [1440, "1 day"], [10080, "7 days"], [43200, "30 days"]];

export function NewJob({ kind, role }: { kind: JobKind; role: Role }) {
  const question = kind === "Question", admin = role === "Administrator";
  const navigate = useNavigate();
  const [seed] = useState((useLocation().state as { deviceIds?: string[] } | null)?.deviceIds);
  const { data: scripts, error } = useApi<Script[]>(`/scripts?kind=${kind}`);
  const [scriptId, setScriptId] = useState("");
  const [target, setTarget] = useState<Target>();
  const [confirm, setConfirm] = useState<{ name: string; count: number; text: string; request: object }>();
  const script = scripts?.find(s => s.id === scriptId);
  const typing = scriptId.startsWith("typed-");
  const platform = typing ? scriptId.slice(6) as Platform : script?.platform;
  const preview = usePreview(target, undefined, platform);
  const count = preview.data?.count ?? 0;
  const start = async (request: object) => navigate(`${base(kind)}/${(await api<{ id: string }>("/jobs", "POST", request)).id}`, { replace: true });
  // The system is part of the choice, because each script works on one of them.
  const options = (builtIn: boolean) => (["Windows", "Linux"] as const).filter(p => scripts?.some(s => s.builtIn === builtIn && s.platform === p)).map(p =>
    <optgroup key={p} label={`${builtIn ? "Built in" : "Your own"}, ${p}`}>{scripts!.filter(s => s.builtIn === builtIn && s.platform === p).map(s => <option key={s.id} value={s.id}>{s.name}</option>)}</optgroup>);
  return <>
    <Link className="back" to={base(kind)}>{question ? "Questions" : "Actions"}</Link>
    <PageHead title={question ? "Ask a question" : "New action"} />
    <ErrorNote message={error} />
    <div className="form-page"><Form label={question ? (count ? `Ask ${devices(count)}` : "Ask") : "Review"} disabled={!count || !(script || typing)} submit={async f => {
      const number = (name: string) => f.get(name) ? Number(f.get(name)) : undefined;
      const request = {
        kind, target, expectedDevices: count, expiresMinutes: number("expires"), maxConcurrent: number("maxConcurrent"), stopAfterFailures: number("stopAfterFailures"),
        ...(typing ? { platform, name: f.get("name"), script: f.get("script"), timeoutSeconds: number("timeout") } : script!.builtIn ? { builtIn: script!.id } : { scriptId: script!.id }),
      };
      if (question) await start(request);
      else setConfirm({ name: typing ? String(f.get("name")) : script!.name, count, text: preview.data!.text, request });
    }}>
      <section className="panel"><h2>{question ? "Question" : "Script"}</h2>
        <select aria-label={question ? "Question" : "Script"} value={scriptId} onChange={e => setScriptId(e.target.value)}>
          <option value="">{question ? "Choose a question" : "Choose a script"}</option>
          {options(false)}{options(true)}
          {admin && <optgroup label="Write one now"><option value="typed-Windows">PowerShell for Windows</option><option value="typed-Linux">Shell script for Linux</option></optgroup>}</select>
        {script && <><p className="muted after">{script.description}</p><details><summary>Show the script</summary><pre>{script.body}</pre></details></>}
        {typing && <div className="after"><ScriptFields question={question} platform={platform!} /></div>}</section>
      <section className="panel"><h2>Devices</h2><TargetPicker groups initial={seed} change={setTarget} /><PreviewNote preview={preview} platform={platform} /></section>
      <section className="panel"><h2>{question ? "Time" : "Limits"}</h2>
        <Field label="Keep it open for" hint="Offline devices receive it if they come back within this time. The list of devices is fixed when you start.">
          <select name="expires" defaultValue={60}>{lifetimes.map(([m, label]) => <option key={m} value={m}>{label}</option>)}</select></Field>
        {!question && <div className="pair"><Field label="Devices at the same time" hint="Leave empty for no limit"><input name="maxConcurrent" type="number" min={1} max={10000} /></Field>
          <Field label="Stop after this many failures" hint="Leave empty to continue regardless"><input name="stopAfterFailures" type="number" min={1} max={10000} /></Field></div>}</section>
    </Form></div>
    {confirm && <Dialog title={`Run on ${devices(confirm.count)}?`} close={() => { setConfirm(undefined); preview.again(); }}>
      <p><strong>{confirm.name}</strong> will run with full rights. Target: {confirm.text}.</p>
      <p>Online devices start within seconds. You can stop devices that have not started yet, but what has already run cannot be undone.</p>
      <Form label={`Run on ${devices(confirm.count)}`} cancel={() => { setConfirm(undefined); preview.again(); }} submit={() => start(confirm.request)}>{null}</Form></Dialog>}
  </>;
}

function ScriptFields({ question, platform, script }: { question: boolean; platform: Platform; script?: Script }) {
  const linux = platform === "Linux", runs = linux ? "Runs as root in bash, or in the program named in a first line such as #!/usr/bin/python3" : "Runs as SYSTEM in Windows PowerShell 5.1";
  return <>
    <div className="pair"><Field label="Name"><input name="name" required maxLength={100} defaultValue={script?.name} /></Field>
      <Field label="Time limit (seconds)"><input name="timeout" type="number" min={5} max={question ? 300 : 14400} required defaultValue={script?.timeoutSeconds ?? (question ? 60 : 600)} /></Field></div>
    <Field label={linux ? "Shell script" : "PowerShell script"} hint={question ? `Print one short answer per line. Devices with the same line are counted together. ${runs}. Only read, never change anything.`
      : `${runs}. Exit code 0 means success.`}>
      <textarea name="script" required maxLength={100000} rows={12} spellCheck={false} defaultValue={script?.body} /></Field>
  </>;
}

// ---- Results ----

const heading = { Question: "Question", Action: "Action", Deployment: "Deployment", Patching: "Updates" };
export function JobPage({ kind, role }: { kind: JobKind; role: Role }) {
  const { id } = useParams();
  const question = kind === "Question", software = kind === "Deployment" || kind === "Patching", operator = role !== "Viewer";
  const [live, setLive] = useState(true);
  const { data: job, error, reload } = useApi<Job>(`/jobs/${id}`, live ? 2 : 30);
  const [tab, setTab] = useState<"Answers" | "Devices">(question ? "Answers" : "Devices");
  const [status, setStatus] = useState("");
  const [cancelling, setCancelling] = useState(false);
  const [approving, setApproving] = useState(false);
  useEffect(() => { if (job) setLive(open(job.counts) > 0); }, [job]);
  if (!job) return <><Back kind={kind} /><PageHead title={heading[kind]} /><ErrorNote message={error} /></>;
  const all = total(job.counts);
  const running = kind === "Action" && !job.stopRequestedAt ? (job.counts.Running ?? 0) : 0;
  const pending = job.awaitingApproval && !job.endedAt && Date.parse(job.expiresAt) > Date.now();
  const stoppable = !job.endedAt && ((job.counts.Waiting ?? 0) + (job.counts.Sent ?? 0) > 0 || watching(job));
  return <>
    <Back kind={kind} />
    <PageHead title={job.name} note={<>{job.targetText}. {scheduled(job) ? "Created" : "Started"} {ago(job.createdAt).toLowerCase()} by {job.createdBy}{job.approvedBy && `, approved by ${job.approvedBy}`}. {progress(job)}{(progress(job) === "In progress" || watching(job)) && <>, open until {when(job.expiresAt)}</>}.</>}>
      {pending && role === "Administrator" && <button className="primary" onClick={() => setApproving(true)}>Approve</button>}
      {operator && (stoppable || running > 0) && <button onClick={() => setCancelling(true)}>{pending ? "Decline" : "Stop"}</button>}</PageHead>
    <ErrorNote message={error} />
    {pending && <p className="notice">Nothing has been sent yet. Another administrator than {job.createdBy} has to approve this before {when(job.expiresAt)}.</p>}
    <div className="counts" role="group" aria-label="Results">{Object.keys(statuses).filter(s => job.counts[s]).map(s =>
      <button key={s} aria-pressed={tab === "Devices" && status === s} onClick={() => { setTab("Devices"); setStatus(status === s && tab === "Devices" ? "" : s); }}>
        <strong>{job.counts[s].toLocaleString()}</strong><JobStatus status={s} question={question} /></button>)}</div>
    {(job.maxConcurrent || job.stopAfterFailures || job.ongoing || job.retries > 0) && <p className="muted">{[job.ongoing && "Also covers devices that match later", job.maxConcurrent && `At most ${devices(job.maxConcurrent)} at the same time`,
      job.stopAfterFailures && `Stops after ${devices(job.stopAfterFailures)} failed`,
      job.retries > 0 && `Up to ${job.retries} further ${job.retries === 1 ? "attempt" : "attempts"} after ${job.retryMinutes} minutes`].filter(Boolean).join(". ")}.</p>}
    {job.software?.command && <details className="panel"><summary>Command (time limit {duration(job.timeoutSeconds * 1000)})</summary><pre>{job.software.command}</pre>{job.software.fileName && <p className="muted after">File: {job.software.fileName}, {bytes(job.software.fileSize)}</p>}</details>}
    {job.patches && job.patches.updates.length > 0 && <details className="panel"><summary>{job.patches.updates.length === 1 ? "1 approved update" : `${job.patches.updates.length} approved updates`}. Each device installs the ones it is missing</summary>
      <ul>{job.patches.updates.map(u => <li key={u.id}>{u.title}</li>)}</ul></details>}
    {job.script && <details className="panel"><summary>Script (time limit {duration(job.timeoutSeconds * 1000)})</summary><pre>{job.script}</pre></details>}
    {question && <div className="tabs" role="tablist"><button role="tab" aria-selected={tab === "Answers"} onClick={() => setTab("Answers")}>Answers</button>
      <button role="tab" aria-selected={tab === "Devices"} onClick={() => { setTab("Devices"); setStatus(""); }}>Devices ({all.toLocaleString()})</button></div>}
    {tab === "Answers" ? <AnswerTable id={job.id} live={live} operator={operator} answered={job.counts.Succeeded ?? 0} />
      : <DeviceTable key={status} job={job} status={status} live={live} operator={operator} clear={() => setStatus("")} />}
    {approving && <Dialog title={`Approve for ${devices(all)}?`} close={() => setApproving(false)}><p><strong>{job.name}</strong>, requested by {job.createdBy}. Target: {job.targetText}. Check the {job.script ? "script" : "command"} on this page first: it runs with full rights.</p>
      <Form label="Approve" cancel={() => setApproving(false)} submit={async () => { await api(`/jobs/${job.id}/approve`, "POST"); setApproving(false); reload(); }}>{null}</Form></Dialog>}
    {cancelling && <Dialog title={pending ? `Decline ${job.name}?` : `Stop ${job.name}?`} close={() => setCancelling(false)}><p>{pending ? "It will not run on any device." : software ? "Devices that have not begun to install will not do so, even if they are downloading. Installations that are already running will finish."
      : stoppable ? "Devices that have not started will not run it." : "No further devices will start it."}</p>
      <Form label={pending ? "Decline" : "Stop"} cancel={() => setCancelling(false)} submit={async f => { await api(`/jobs/${job.id}/cancel${f.get("running") ? "?running=true" : ""}`, "POST"); setCancelling(false); reload(); }}>
        {running > 0 && <><label className="check"><input type="checkbox" name="running" defaultChecked={!stoppable} />Also end it on {devices(running)} where it is running now</label>
          <p className="muted">Whatever the script has already changed stays changed. This needs agent 0.8.0; older agents let it finish.</p></>}</Form></Dialog>}
  </>;
}

/** Turns a set of devices into the target of something new. */
function UseDevices({ ids, job }: { ids: string[]; job?: Job }) {
  const navigate = useNavigate();
  const limited = useContext(Limited);
  const [grouping, setGrouping] = useState(false);
  const [saved, setSaved] = useState(false);
  return <>{job?.packageId && <button disabled={!ids.length} onClick={() => navigate(`/software/${job.packageId}/deploy${job.software?.uninstall ? "?uninstall=1" : ""}`, { state: { deviceIds: ids } })}>Deploy again</button>}
    <button className={job?.packageId ? undefined : "primary"} disabled={!ids.length} onClick={() => navigate("/actions/new", { state: { deviceIds: ids } })}>{ids.length ? `New action on ${devices(ids.length)}` : "New action"}</button>
    {!limited && <button disabled={!ids.length} onClick={() => setGrouping(true)}>Save as group</button>}{saved && <span role="status">Group saved.</span>}
    {grouping && <NewGroup deviceIds={ids} close={ok => { setGrouping(false); setSaved(ok); }} />}</>;
}

function AnswerTable({ id, live, operator, answered }: { id: string; live: boolean; operator: boolean; answered: number }) {
  const { data, error } = useApi<Answers>(`/jobs/${id}/answers`, live ? 2 : 0);
  const [filter, setFilter] = useState("");
  const [picked, setPicked] = useState<string[]>([]);
  const [limit, setLimit] = useState(100);
  if (!data) return <ErrorNote message={error} />;
  if (data.total === 0) return <section className="panel empty"><p>{live ? "Waiting for the first answer…" : "No device answered."}</p></section>;
  const found = data.items.filter(a => a.answer.toLowerCase().includes(filter.toLowerCase()));
  const max = Math.max(...data.items.map(a => a.count));
  const ids = [...new Set(data.items.filter(a => picked.includes(a.answer)).flatMap(a => a.deviceIds))];
  return <>
    <ErrorNote message={error} />
    <div className="filters"><input type="search" aria-label="Filter answers" placeholder="Filter answers" value={filter} onChange={e => { setFilter(e.target.value); setLimit(100); }} />
      {operator && <UseDevices ids={ids} />}</div>
    <div className="table-wrap"><table><thead><tr>{operator && <th />}<th>Answer</th><th>Devices</th></tr></thead>
      <tbody>{found.slice(0, limit).map(a => <tr key={a.answer}>
        {operator && <td className="tick"><input type="checkbox" aria-label={`Select ${a.answer}`} checked={picked.includes(a.answer)}
          onChange={e => setPicked(e.target.checked ? [...picked, a.answer] : picked.filter(x => x !== a.answer))} /></td>}
        <td className="wrap">{a.answer}</td><td className="count-bar" title={`${(100 * a.count / Math.max(answered, 1)).toFixed(0)}% of devices that answered`}>
          <div className="bar" style={{ width: `calc((100% - 6ch) * ${a.count / max})` }} /><span>{a.count.toLocaleString()}</span></td></tr>)}</tbody></table></div>
    {found.length > limit && <div className="pager"><button onClick={() => setLimit(limit + 200)}>Show more</button><span>{limit} of {found.length.toLocaleString()}</span></div>}
    {data.total > data.items.length && <p className="muted">Only the {data.items.length.toLocaleString()} most common of {data.total.toLocaleString()} different answers are listed.</p>}
  </>;
}

function DeviceTable({ job, status, live, operator, clear }: { job: Job; status: string; live: boolean; operator: boolean; clear: () => void }) {
  const question = job.kind === "Question", software = job.kind === "Deployment" || job.kind === "Patching";
  const [search, setSearch] = useState("");
  const [term, setTerm] = useState("");
  const [page, setPage] = useState(1);
  const [shown, setShown] = useState<string>();
  useEffect(() => { const t = setTimeout(() => { setTerm(search); setPage(1); }, 250); return () => clearTimeout(t); }, [search]);
  const { data, error } = useApi<JobDevices>(`/jobs/${job.id}/devices?${new URLSearchParams({ ...(status && { status }), search: term, page: String(page) })}`, live ? 2 : 0);
  return <>
    <div className="filters"><input type="search" aria-label="Search devices" placeholder="Device name" value={search} onChange={e => setSearch(e.target.value)} />
      {status && <button onClick={clear}>Show all statuses</button>}
      {operator && <UseDevices ids={data?.deviceIds ?? []} job={job} />}</div>
    <ErrorNote message={error} />
    {data && (data.items.length === 0 ? <section className="panel empty"><p>No devices match.</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Device</th><th>Status</th><th>{question ? "Answer" : software ? "Result" : "Output"}</th><th>Exit code</th><th>Took</th><th>Finished</th></tr></thead>
        <tbody>{data.items.map(d => <tr key={d.deviceId}><td><Link to={`/devices/${d.deviceId}`}>{d.hostname}</Link></td><td><JobStatus status={d.status} question={question} /></td>
          <td className="output">{d.note && <div>{d.note}{d.status === "Waiting" && d.notBefore && ` Next: ${when(d.notBefore)}.`}{d.restartNeeded && ". Restart needed"}</div>}{d.error && <div>{d.error}</div>}{!software && d.output && <code>{d.output.trim().slice(0, 200)}</code>}
            {(question || operator) && d.finishedAt && <button className="quiet" onClick={() => setShown(d.deviceId)}>Details</button>}</td>
          <td>{d.exitCode}</td><td>{d.durationMs != null && duration(d.durationMs)}</td><td title={when(d.finishedAt)}>{d.finishedAt && ago(d.finishedAt)}</td></tr>)}</tbody></table></div>)}
    {data && <Pager page={page} total={data.total} size={data.pageSize} go={setPage} />}
    {shown && <ResultDialog job={job.id} device={shown} question={question} close={() => setShown(undefined)} />}
  </>;
}

function ResultDialog({ job, device, question = false, close }: { job: string; device: string; question?: boolean; close: () => void }) {
  const { data: r, error } = useApi<JobResultRow>(`/jobs/${job}/devices/${device}`);
  return <Dialog wide title={r?.hostname ?? "Result"} close={close}>
    <ErrorNote message={error} />
    {r && <><p><JobStatus status={r.status} question={question} />{r.note && ` ${r.note}.`}{r.restartNeeded && " Restart needed."}{r.exitCode != null && ` Exit code ${r.exitCode}.`}{r.durationMs != null && ` Took ${duration(r.durationMs).toLowerCase()}.`} {r.finishedAt && when(r.finishedAt)}</p>
      {r.error && <p>{r.error}</p>}{r.output?.trim() ? <pre>{r.output}</pre> : <p className="muted">It printed nothing.</p>}
      {r.truncated && <p className="muted">The output was longer. Only the first part is kept.</p>}</>}
    <div className="form-actions"><button onClick={close}>Close</button></div></Dialog>;
}

/** The actions a single device has received, newest first. */
export function DeviceActions({ id, operator }: { id: string; operator: boolean }) {
  const { data, error } = useApi<(JobResultRow & { jobId: string; name: string; kind: JobKind; createdAt: string; createdBy: string })[]>(`/devices/${id}/jobs`, 10);
  const [shown, setShown] = useState<string>();
  return <><ErrorNote message={error} />
    {data && (data.length === 0 ? <section className="panel empty"><p>No actions, deployments or updates have been started for this device.</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Action</th><th>Status</th><th>Started</th><th>Result</th></tr></thead>
        <tbody>{data.map(j => <tr key={j.jobId}><td><Link to={`${base(j.kind)}/${j.jobId}`}>{j.name}</Link></td><td><JobStatus status={j.status} /></td><td title={when(j.createdAt)}>{ago(j.createdAt)} by {j.createdBy}</td>
          <td className="wrap">{j.error ?? (j.note ? `${j.note}${j.restartNeeded ? ". Restart needed" : ""}` : j.exitCode != null && `Exit code ${j.exitCode}`)}{operator && j.finishedAt && <button className="quiet" onClick={() => setShown(j.jobId)}>Details</button>}</td></tr>)}</tbody></table></div>)}
    {shown && <ResultDialog job={shown} device={id} close={() => setShown(undefined)} />}</>;
}

// ---- Library ----

export function Scripts({ admin }: { admin: boolean }) {
  const [params, setParams] = useSearchParams();
  const kind: JobKind = params.get("kind") === "Question" ? "Question" : "Action";
  const question = kind === "Question";
  const { data, error, reload } = useApi<Script[]>(`/scripts?kind=${kind}`);
  const [editing, setEditing] = useState<Script | "new">();
  const [deleting, setDeleting] = useState<Script>();
  const [system, setSystem] = useState<Platform>("Windows");
  const script = editing === "new" ? undefined : editing;
  const close = () => setEditing(undefined);
  return <>
    <PageHead title="Scripts" note="The library behind questions and actions. Operators can run what is here; only administrators can change it.">
      {admin && <button className="primary" onClick={() => setEditing("new")}>{question ? "New question" : "New script"}</button>}</PageHead>
    <div className="tabs" role="tablist">{(["Action", "Question"] as const).map(k => <button key={k} role="tab" aria-selected={k === kind} onClick={() => setParams({ kind: k }, { replace: true })}>
      {k === "Action" ? "For actions" : "For questions"}</button>)}</div>
    <ErrorNote message={error} />
    {data && <div className="table-wrap"><table><thead><tr><th>Name</th><th>System</th><th>Description</th><th>Time limit</th><th>Source</th><th /></tr></thead>
      <tbody>{data.map(s => <tr key={s.id}><td>{s.name}</td><td>{s.platform}</td><td className="wrap">{s.description}</td><td>{duration(s.timeoutSeconds * 1000)}</td>
        <td>{s.builtIn ? "Built in" : `${s.updatedBy}, ${ago(s.updatedAt).toLowerCase()}`}</td>
        <td className="row-actions"><button className="quiet" onClick={() => setEditing(s)}>{admin && !s.builtIn ? "Edit" : "View"}</button>
          {admin && !s.builtIn && <button className="quiet" onClick={() => setDeleting(s)}>Delete</button>}</td></tr>)}</tbody></table></div>}
    {editing && (script && (script.builtIn || !admin) ? <Dialog wide title={script.name} close={close}><p>{script.description}</p><pre>{script.body}</pre>
      <div className="form-actions"><button onClick={close}>Close</button></div></Dialog> :
      <Dialog wide title={script ? `Edit ${script.name}` : question ? "New question" : "New script"} close={close}>
        <Form label="Save" cancel={close} submit={async f => {
          await api(script ? `/scripts/${script.id}` : "/scripts", script ? "PUT" : "POST",
            { kind, platform: script?.platform ?? system, name: f.get("name"), description: f.get("description"), body: f.get("script"), timeoutSeconds: Number(f.get("timeout")) });
          close(); reload();
        }}><Field label="Description"><input name="description" maxLength={300} defaultValue={script?.description} /></Field>{!script && <Field label="For"><select value={system} onChange={e => setSystem(e.target.value as Platform)}><option>Windows</option><option>Linux</option></select></Field>}
          <ScriptFields question={question} platform={script?.platform ?? system} script={script} /></Form></Dialog>)}
    {deleting && <Dialog title={`Delete ${deleting.name}?`} close={() => setDeleting(undefined)}><p>It can no longer be chosen. Past results keep their own copy of the script.</p>
      <Form label="Delete" cancel={() => setDeleting(undefined)} submit={async () => { await api(`/scripts/${deleting.id}`, "DELETE"); setDeleting(undefined); reload(); }}>{null}</Form></Dialog>}
  </>;
}
