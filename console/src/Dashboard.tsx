import { useContext, useMemo, useState } from "react";
import { Link } from "react-router";
import { ago, useApi, type Count, type DashboardData, type FleetDevice } from "./api";
import { Trends } from "./Monitoring";
import { actionName, ErrorNote, Limited, PageHead } from "./ui";

export function Dashboard({ admin }: { admin: boolean }) {
  const limited = useContext(Limited);
  const { data, error } = useApi<DashboardData>("/dashboard", 15);
  if (!data) return <><PageHead title="Dashboard" /><ErrorNote message={error} /></>;
  const empty = data.total + data.pending === 0;
  const checks: Check[] = [
    { label: "Devices to approve", count: data.pending, to: "/devices?status=pending", kind: "warning" },
    { label: "Jobs to approve", count: data.jobApprovals, to: "/approvals", kind: "warning" },
    { label: "App requests", count: data.appRequests, to: "/software?tab=requests", kind: "warning" },
    { label: "Under 10% disk free", count: data.lowDisk, to: "/devices?status=lowdisk", kind: "critical" },
    { label: "Failed actions, 7 days", count: data.failedActions, to: "/actions", kind: "critical" },
    { label: "Failed installs, 7 days", count: data.failedInstalls, to: "/software?tab=deployments", kind: "critical" },
    { label: "Missing security updates", count: data.missingSecurity, to: "/devices?status=unpatched", kind: "warning" },
    { label: "Waiting for a restart", count: data.restartPending, to: "/devices?status=restart", kind: "warning" },
    ...data.missingAgents != null ? [{ label: "Missing the agent", count: data.missingAgents, to: "/directory", kind: "warning" } as const] : [],
  ];
  return <>
    <PageHead title="Dashboard" />
    <ErrorNote message={error} />
    {empty ? <section className="panel empty"><h2>No devices yet</h2>
      <p>Create an enrollment key, then install the agent on a Windows PC. It will appear here after its first check-in.</p>
      {admin && <Link className="button primary" to="/enrollment">Create an enrollment key</Link>}</section> : <>
      <div className="overview">
        <Fleet data={data} />
        <Attention checks={checks} />
      </div>
      <div className="columns">
        <section className="panel"><h2>Operating systems</h2><Bars rows={data.operatingSystems} total={data.total} /></section>
        <section className="panel"><h2>Agent versions</h2><Bars rows={data.agentVersions} total={data.total} /></section>
      </div>
      {!limited && <Trends />}
      {data.activity.length > 0 && <section className="panel"><h2>Recent device activity</h2>
        <ul className="activity">{data.activity.map(a => <li key={a.id}><span>{actionName(a)}</span><strong>{a.target}</strong>
          <span className="muted">{a.actor === "agent" ? "" : `by ${a.actor}`}</span><time className="muted" dateTime={a.at}>{ago(a.at)}</time></li>)}</ul></section>}
    </>}
  </>;
}

const issues = (d: FleetDevice) => [d.unpatched && "missing security updates", d.restart && "waiting for a restart", d.lowDisk && "under 10% disk free"].filter(Boolean);
const stateOf = (d: FleetDevice): keyof typeof order => !d.online ? "offline" : issues(d).length ? "look" : "ready";
const order = { look: 0, ready: 1, offline: 2 };

/** Every device is one slanted mark, like the two in the logo. The Devices page holds the same facts as a table. */
function Fleet({ data }: { data: DashboardData }) {
  const [over, setOver] = useState<FleetDevice>();
  const marks = useMemo(() => data.fleet.map(d => ({ d, state: stateOf(d) })).sort((a, b) => order[a.state] - order[b.state]), [data.fleet]);
  const count = (state: string) => marks.filter(m => m.state === state).length;
  const size = marks.length <= 60 ? "large" : marks.length <= 300 ? "medium" : "small";
  return <section className="panel fleet">
    <div className="fleet-head">
      <Link to="/devices"><strong>{data.total.toLocaleString()}</strong> managed {data.total === 1 ? "device" : "devices"}</Link>
      <Link to="/devices?status=online"><strong>{data.online.toLocaleString()}</strong> online</Link>
      <Link to="/devices?status=offline"><strong>{data.offline.toLocaleString()}</strong> offline</Link>
    </div>
    {marks.length > 0 && <>
      <div className={`marks ${size}`} aria-hidden="true" onMouseLeave={() => setOver(undefined)}>
        {marks.map(({ d, state }) => <Link key={d.id} to={`/devices/${d.id}`} tabIndex={-1} onMouseEnter={() => setOver(d)}><i className={state} /></Link>)}</div>
      <p className="fleet-key">{over ? <><strong>{over.hostname}</strong> <span className="muted">{[over.online ? "online" : "offline", ...issues(over)].join(", ")}</span></>
        : <><span><i className="ready" aria-hidden="true" />{count("ready").toLocaleString()} online, no known issues</span>
          <span><i className="look" aria-hidden="true" />{count("look").toLocaleString()} online, needs attention</span>
          <span><i className="offline" aria-hidden="true" />{count("offline").toLocaleString()} offline</span></>}</p></>}
  </section>;
}

interface Check { label: string; count: number; to: string; kind: "warning" | "critical" }

/** What needs a person comes first. Checks with nothing to report shrink to one quiet list. */
function Attention({ checks }: { checks: Check[] }) {
  const open = checks.filter(c => c.count > 0), clear = checks.filter(c => c.count === 0);
  return <section className="panel attention"><h2>{open.length ? "Needs attention" : "Nothing needs attention"}</h2>
    {open.length > 0 && <ul>{open.map(c => <li key={c.label}><Link to={c.to}><i className={`dot ${c.kind}`} aria-hidden="true" /><span>{c.label}</span><strong>{c.count.toLocaleString()}</strong></Link></li>)}</ul>}
    {clear.length > 0 && <div className="clear"><h3>All clear</h3><ul>{clear.map(c => <li key={c.label}><Link to={c.to}>{c.label}</Link></li>)}</ul></div>}
  </section>;
}

/** Horizontal bars. Every row prints its name and value, so the chart is also its own table. */
function Bars({ rows, total }: { rows: Count[]; total: number }) {
  if (rows.length === 0) return <p className="muted">No data yet.</p>;
  const shown = rows.length > 8 ? [...rows.slice(0, 7), { name: "Other", count: rows.slice(7).reduce((n, r) => n + r.count, 0) }] : rows;
  const max = Math.max(...shown.map(r => r.count));
  return <table className="bars"><tbody>{shown.map(r => {
    const share = `${(100 * r.count / total).toFixed(0)}% of managed devices`;
    return <tr key={r.name} data-tip={share}><th scope="row">{r.name || "Unknown"}</th>
      <td><div className="bar" style={{ width: `calc((100% - 5ch) * ${r.count / max})` }} /><span>{r.count.toLocaleString()}</span></td></tr>;
  })}</tbody></table>;
}
