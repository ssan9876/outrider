import { useState, type PointerEvent } from "react";
import { Link } from "react-router";
import { ago, api, bytes, useApi, when, type AlertItem, type AlertRule, type AlertSettings, type BackupStatus, type DayFigures, type DeviceGroup, type ReportTable } from "./api";
import { ErrorNote, Field, Form, PageHead } from "./ui";

// ---- Alerts ----

const subjects = 10;
export function Alerts({ admin }: { admin: boolean }) {
  const { data, error } = useApi<AlertItem[]>("/alerts", 30);
  const [all, setAll] = useState<string[]>([]);
  const open = data?.filter(a => !a.closedAt) ?? [], closed = data?.filter(a => a.closedAt) ?? [];
  return <><PageHead title="Alerts" note="Checked every five minutes. An alert closes by itself when the problem is gone.">{admin && <Link className="button" to="/settings">Alert settings</Link>}</PageHead>
    <ErrorNote message={error} />
    {data && open.length === 0 && <section className="panel empty"><p>No open alerts.</p></section>}
    {open.map(a => <section className="panel" key={a.id}><h2>{a.title} ({a.count.toLocaleString()})</h2>
      <p className="muted">Since {when(a.openedAt)}{a.mailedAt && `. Last mail ${ago(a.mailedAt).toLowerCase()}`}</p>
      <ul>{a.subjects.slice(0, all.includes(a.id) ? undefined : subjects).map((s, i) => <li key={i}>{s.deviceId ? <Link to={`/devices/${s.deviceId}`}>{s.text}</Link> : s.text}</li>)}</ul>
      {a.subjects.length > subjects && !all.includes(a.id) && <button className="quiet" onClick={() => setAll([...all, a.id])}>Show {a.count > a.subjects.length ? `the first ${a.subjects.length}` : "all"}</button>}</section>)}
    {closed.length > 0 && <><h2>Earlier alerts</h2><div className="table-wrap"><table><thead><tr><th>Alert</th><th>From</th><th>Until</th></tr></thead>
      <tbody>{closed.map(a => <tr key={a.id}><td>{a.title}</td><td>{when(a.openedAt)}</td><td>{when(a.closedAt)}</td></tr>)}</tbody></table></div></>}</>;
}

const rules: Record<string, [text: string, unit?: string, hint?: string]> = {
  Offline: ["A device has not been seen for", "days"], LowDisk: ["A disk has less free space than", "percent"], Unpatched: ["An approved update is still missing after", "days"],
  FailedJobs: ["An action, deployment or update fails on a device"], AgentUpdate: ["An agent cannot be updated"], Waiting: ["Someone has waited more than an hour for a decision"],
  Server: ["The backup or Active Directory fails, or the server's own disk has less free space than", "percent"], SignIn: ["An account is locked after wrong sign-ins"],
};

export function AlertSettingsForm() {
  const { data, error, reload } = useApi<AlertSettings>("/alerts/settings");
  const [mail, setMail] = useState<boolean>();
  const [note, setNote] = useState<string>();
  const [problem, setProblem] = useState<string>();
  if (!data) return <ErrorNote message={error} />;
  const useMail = mail ?? !!data.mail;
  return <Form label="Save alerts" submit={async f => {
    const text = (name: string) => String(f.get(name) ?? "").trim();
    await api("/alerts/settings", "PUT", {
      rules: data.rules.map((r): AlertRule => ({ kind: r.kind, on: f.has(`on-${r.kind}`), value: Number(f.get(`value-${r.kind}`) ?? r.value) })),
      mail: useMail ? { server: text("server"), port: Number(f.get("port")), encrypt: f.has("encrypt"), from: text("from"), to: text("to").split(/[,;\s]+/).filter(Boolean), username: text("username") || null, password: f.get("password") || null } : null,
    });
    setNote("Alerts saved."); setProblem(undefined); reload();
  }}><section className="panel"><h2>Alerts</h2>
    {data.rules.map(r => { const [text, unit] = rules[r.kind]; return <label className="check alert-rule" key={r.kind}><input type="checkbox" name={`on-${r.kind}`} defaultChecked={r.on} />
      <span>{text} {unit && <><input type="number" name={`value-${r.kind}`} aria-label={`${text} (${unit})`} min={1} max={unit === "percent" ? 50 : 365} defaultValue={r.value} required /> {unit}</>}</span></label>; })}
    <h3>Mail</h3>
    <label className="check"><input type="checkbox" checked={useMail} onChange={e => setMail(e.target.checked)} />Send new alerts by mail</label>
    {useMail && <><div className="pair"><Field label="Mail server"><input name="server" required defaultValue={data.mail?.server} placeholder="mail.company.local" /></Field>
      <Field label="Port"><input name="port" type="number" min={1} max={65535} required defaultValue={data.mail?.port ?? 25} /></Field></div>
      <div className="pair"><Field label="From"><input name="from" type="email" required defaultValue={data.mail?.from} /></Field><Field label="To" hint="Separate addresses with commas"><input name="to" required defaultValue={data.mail?.to.join(", ")} /></Field></div>
      <label className="check"><input type="checkbox" name="encrypt" defaultChecked={data.mail?.encrypt ?? false} />Encrypt the connection (STARTTLS)</label>
      <div className="pair"><Field label="Username (optional)"><input name="username" autoComplete="off" defaultValue={data.mail?.username} /></Field>
        <Field label="Password" hint={data.mail?.hasPassword ? "Leave empty to keep the current one" : "Needs encryption"}><input name="password" type="password" autoComplete="new-password" /></Field></div></>}
    {data.mailError && <ErrorNote message={`The last mail could not be sent. ${data.mailError}`} />}<ErrorNote message={problem} />{note && <p role="status">{note}</p>}
    {data.mail && <button type="button" onClick={() => { setNote("Sending…"); setProblem(undefined); api("/alerts/test", "POST").then(() => setNote("Test mail sent."), (e: Error) => { setNote(undefined); setProblem(e.message); }); }}>Send a test mail</button>}
  </section></Form>;
}

// ---- Backups ----

export function BackupPanel() {
  const { data, error, reload } = useApi<BackupStatus>("/backups");
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string>();
  const run = (work: Promise<unknown>) => { setBusy(true); setProblem(undefined); work.then(reload, (e: Error) => setProblem(e.message)).finally(() => setBusy(false)); };
  const last = data?.files[0];
  return <section className="panel"><h2>Backups</h2><ErrorNote message={error ?? problem ?? (data?.backupError && `The last backup failed. ${data.backupError}`)} />
    {data && <><label className="check"><input type="checkbox" checked={data.backups} disabled={busy} onChange={e => run(api("/backups", "PUT", { backups: e.target.checked }))} />Make a backup every night</label>
      <p>{last ? <>Last backup: {when(last.at)} ({bytes(last.size)}). {data.files.length} kept.</> : "No backup yet."}</p>
      <p className="muted">They are in <code>{data.folder}</code> on the server. Copy them to another machine as well, and keep them safe: a backup contains the keys that devices trust.</p>
      <button disabled={busy} onClick={() => run(api("/backups", "POST"))}>{busy ? "Working…" : "Back up now"}</button></>}</section>;
}

// ---- Reports ----

const reports: [id: string, name: string, text: string][] = [
  ["devices", "Devices", "Every device with its hardware, Windows version and last contact"], ["patching", "Update status", "What each device is missing, and which ring it is in"],
  ["updates", "Updates", "How many devices have or miss each update"], ["software", "Software", "Every program and version with its number of devices"], ["installations", "Software by device", "Every program on every device"],
];

export function Reports() {
  const [report, setReport] = useState("devices");
  const [group, setGroup] = useState("");
  const { data: groups } = useApi<DeviceGroup[]>("/groups");
  const query = new URLSearchParams(group ? { groupId: group } : {});
  const { data, error } = useApi<ReportTable>(`/reports/${report}?${query}`);
  const cell = (value: unknown) => typeof value === "boolean" ? (value ? "Yes" : "No") : typeof value === "string" && /^\d{4}-\d\d-\d\dT/.test(value) ? when(value) : typeof value === "number" ? value.toLocaleString() : value as string;
  return <><PageHead title="Reports" note={reports.find(r => r[0] === report)![2]}><a className="button primary" href={`/api/reports/${report}?${query}${group ? "&" : ""}format=csv`} download>Download as CSV</a></PageHead>
    <div className="filters"><select aria-label="Report" value={report} onChange={e => setReport(e.target.value)}>{reports.map(([id, name]) => <option key={id} value={id}>{name}</option>)}</select>
      <select aria-label="Devices" value={group} onChange={e => setGroup(e.target.value)}><option value="">All devices</option>{groups?.map(g => <option key={g.id} value={g.id}>{g.name}</option>)}</select></div>
    <ErrorNote message={error} />
    {data && (data.total === 0 ? <section className="panel empty"><p>Nothing to report yet.</p></section> : <><div className="table-wrap"><table><thead><tr>{data.columns.map(c => <th key={c}>{c.replace(" (UTC)", "")}</th>)}</tr></thead>
      <tbody>{data.rows.map((row, i) => <tr key={i}>{row.map((value, j) => <td key={j}>{cell(value)}</td>)}</tr>)}</tbody></table></div>
      {data.total > data.rows.length && <p className="muted">The first {data.rows.length} of {data.total.toLocaleString()} rows. The download has all of them.</p>}</>)}</>;
}

// ---- Charts ----

const dayName = (day: string) => new Date(`${day}T12:00`).toLocaleDateString(undefined, { month: "short", day: "numeric" });

/** Two separate charts, because a share and a number do not belong on one scale. */
export function Trends() {
  const { data } = useApi<DayFigures[]>("/dashboard/trend", 600);
  if (!data) return null;
  if (data.length < 2) return <section className="panel"><h2>Over time</h2><p className="muted">Charts of update status and device numbers appear here after the second day.</p></section>;
  const patched = data.filter(d => d.scanned > 0).map(d => ({ day: d.day, value: 100 * (1 - d.unpatched / d.scanned) }));
  return <div className="columns">
    {patched.length > 1 && <Line title="Devices with all security updates" points={patched} max={100} show={v => `${v.toFixed(0)}%`} />}
    <Line title="Managed devices" points={data.map(d => ({ day: d.day, value: d.devices }))} show={v => Math.round(v).toLocaleString()} /></div>;
}

function Line({ title, points, max, show }: { title: string; points: { day: string; value: number }[]; max?: number; show: (value: number) => string }) {
  const [over, setOver] = useState<number>();
  const [table, setTable] = useState(false);
  const width = 480, height = 150, left = 40, right = 12, top = 10, bottom = 22;
  const highest = Math.max(...points.map(p => p.value), 1);
  const step = 10 ** Math.floor(Math.log10(highest)), limit = max ?? Math.ceil(highest / step + 0.0001) * step;
  // Days without the server leave a gap in time, so the position follows the date.
  const time = points.map(p => Date.parse(p.day)), span = time.at(-1)! - time[0];
  const x = (i: number) => left + (width - left - right) * (time[i] - time[0]) / span, y = (v: number) => top + (height - top - bottom) * (1 - v / limit);
  const move = (e: PointerEvent<SVGSVGElement>) => {
    const box = e.currentTarget.getBoundingClientRect(), at = (e.clientX - box.left) * width / box.width;
    setOver(points.reduce((best, _, i) => Math.abs(x(i) - at) < Math.abs(x(best) - at) ? i : best, 0));
  };
  const shown = over ?? points.length - 1;
  return <section className="panel trend"><h2>{title}</h2>
    <p className="trend-value"><strong>{show(points[shown].value)}</strong> <span className="muted">{dayName(points[shown].day)}</span></p>
    <svg viewBox={`0 0 ${width} ${height}`} role="img" aria-label={`${title}: ${show(points[0].value)} on ${dayName(points[0].day)}, ${show(points.at(-1)!.value)} on ${dayName(points.at(-1)!.day)}`} onPointerMove={move} onPointerLeave={() => setOver(undefined)}>
      {[0, limit / 2, limit].map(v => <g key={v}><line className="grid" x1={left} x2={width - right} y1={y(v)} y2={y(v)} /><text x={left - 6} y={y(v) + 4} textAnchor="end">{show(v)}</text></g>)}
      <text x={left} y={height - 5}>{dayName(points[0].day)}</text><text x={width - right} y={height - 5} textAnchor="end">{dayName(points.at(-1)!.day)}</text>
      {over != null && <line className="cross" x1={x(over)} x2={x(over)} y1={top} y2={height - bottom} />}
      <polyline points={points.map((p, i) => `${x(i)},${y(p.value)}`).join(" ")} />
      <circle cx={x(shown)} cy={y(points[shown].value)} r={4} /></svg>
    <button className="quiet" aria-expanded={table} onClick={() => setTable(!table)}>{table ? "Hide the numbers" : "Show the numbers"}</button>
    {table && <div className="table-wrap"><table><thead><tr><th>Day</th><th>{title}</th></tr></thead><tbody>{[...points].reverse().map(p => <tr key={p.day}><td>{dayName(p.day)}</td><td>{show(p.value)}</td></tr>)}</tbody></table></div>}
  </section>;
}
