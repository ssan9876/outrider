import { Link } from "react-router";
import { ago, useApi, type Count, type DashboardData } from "./api";
import { actionName, ErrorNote, PageHead } from "./ui";

export function Dashboard({ admin }: { admin: boolean }) {
  const { data, error } = useApi<DashboardData>("/dashboard", 15);
  if (!data) return <><PageHead title="Dashboard" /><ErrorNote message={error} /></>;
  const empty = data.total + data.pending === 0;
  return <>
    <PageHead title="Dashboard" />
    <ErrorNote message={error} />
    {empty ? <section className="panel empty"><h2>No devices yet</h2>
      <p>Create an enrollment key, then install the agent on a Windows PC. It will appear here after its first check-in.</p>
      {admin && <Link className="button primary" to="/enrollment">Create an enrollment key</Link>}</section> : <>
      <div className="tiles">
        <Tile label="Managed devices" value={data.total} to="/devices" />
        <Tile label="Online" value={data.online} to="/devices?status=online" dot="good" />
        <Tile label="Offline" value={data.offline} to="/devices?status=offline" dot="idle" />
        <Tile label="Devices to approve" value={data.pending} to="/devices?status=pending" dot={data.pending ? "warning" : undefined} />
        {data.missingAgents != null && <Tile label="Missing the agent" value={data.missingAgents} to="/directory" dot={data.missingAgents ? "warning" : undefined} />}
        <Tile label="App requests" value={data.appRequests} to="/software?tab=requests" dot={data.appRequests ? "warning" : undefined} />
        <Tile label="Failed actions, 7 days" value={data.failedActions} to="/actions" dot={data.failedActions ? "critical" : undefined} />
        <Tile label="Failed installs, 7 days" value={data.failedInstalls} to="/software?tab=deployments" dot={data.failedInstalls ? "critical" : undefined} />
        <Tile label="Missing security updates" value={data.missingSecurity} to="/devices?status=unpatched" dot={data.missingSecurity ? "warning" : undefined} />
        <Tile label="Waiting for a restart" value={data.restartPending} to="/devices?status=restart" dot={data.restartPending ? "warning" : undefined} />
        <Tile label="Under 10% disk free" value={data.lowDisk} to="/devices?status=lowdisk" dot={data.lowDisk ? "critical" : undefined} />
      </div>
      <div className="columns">
        <section className="panel"><h2>Operating systems</h2><Bars rows={data.operatingSystems} total={data.total} /></section>
        <section className="panel"><h2>Agent versions</h2><Bars rows={data.agentVersions} total={data.total} /></section>
      </div>
      <section className="panel"><h2>Recent device activity</h2>
        <ul className="activity">{data.activity.map(a => <li key={a.id}><span>{actionName(a)}</span><strong>{a.target}</strong>
          <span className="muted">{a.actor === "agent" ? "" : `by ${a.actor}`}</span><time className="muted" dateTime={a.at}>{ago(a.at)}</time></li>)}</ul></section>
    </>}
  </>;
}

const Tile = ({ label, value, to, dot }: { label: string; value: number; to: string; dot?: string }) =>
  <Link className="tile" to={to}><span>{dot && <i className={`dot ${dot}`} aria-hidden="true" />}{label}</span><strong>{value.toLocaleString()}</strong></Link>;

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
