import { useContext, useEffect, useState } from "react";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { ago, api, size, useApi, when, type DeviceDetail, type DeviceList, type Role } from "./api";
import { DevicePatches } from "./Patching";
import { DeviceActions } from "./Jobs";
import { devices } from "./Targets";
import { Dialog, ErrorNote, Field, Form, Limited, PageHead, Pager, Status, Tags } from "./ui";

export function Devices({ role }: { role: Role }) {
  const [params, setParams] = useSearchParams();
  const status = params.get("status") ?? "";
  const search = params.get("search") ?? "";
  const page = Math.max(1, Number(params.get("page")) || 1);
  const [typed, setTyped] = useState(search);
  const update = (next: Record<string, string>) => setParams(p => {
    for (const [k, v] of Object.entries({ page: "", ...next })) v ? p.set(k, v) : p.delete(k);
    return p;
  }, { replace: true });
  useEffect(() => {
    if (typed === search) return;
    const t = setTimeout(() => update({ search: typed }), 250);
    return () => clearTimeout(t);
  }, [typed]);
  const { data, error, reload } = useApi<DeviceList>(`/devices?${new URLSearchParams({ status, search, page: String(page) })}`, 15);
  const [chosen, setChosen] = useState<string[]>([]);
  const [actionError, setActionError] = useState<string>();
  const [busy, setBusy] = useState(false);
  const navigate = useNavigate();
  const approving = status === "pending";
  // Pending devices can be approved and active ones can receive an action. Only what is on screen counts as selected.
  const eligible = role === "Viewer" ? [] : data?.items.filter(d => d.status === (approving ? "Pending" : "Active")).map(d => d.id) ?? [];
  const picked = chosen.filter(id => eligible.includes(id));
  const approve = () => {
    setBusy(true);
    api("/devices/approve", "POST", { ids: picked }).then(() => { setChosen([]); setActionError(undefined); reload(); }, (e: Error) => setActionError(e.message))
      .finally(() => setBusy(false));
  };
  // Everything that waits and matches the search, on all pages. The names are shown first, so nobody approves a device unseen.
  const [all, setAll] = useState<DeviceList["items"]>();
  const [allSearch, setAllSearch] = useState("");
  const listAll = async () => {
    setBusy(true);
    try {
      const found = new Map<string, DeviceList["items"][number]>();
      for (let p = 1, pages = 1; p <= pages; p++) {
        const part = await api<DeviceList>(`/devices?${new URLSearchParams({ status: "pending", search, page: String(p) })}`);
        pages = Math.ceil(part.total / part.pageSize);
        part.items.forEach(d => found.set(d.id, d));
      }
      setActionError(undefined); setAllSearch(search); setAll([...found.values()]);
    } catch (e) { setActionError((e as Error).message); } finally { setBusy(false); }
  };
  const ready = all?.filter(d => !d.duplicate) ?? [];
  const approveAll = async () => {
    for (let i = 0; i < ready.length; i += 500) await api("/devices/approve", "POST", { ids: ready.slice(i, i + 500).map(d => d.id) });
    setAll(undefined); setChosen([]); reload();
  };
  return <>
    <PageHead title="Devices" note={data && `${data.total.toLocaleString()} ${data.total === 1 ? "device" : "devices"}`}>
      {approving && eligible.length > 0 && <button disabled={busy} onClick={listAll}>Approve all {data?.total.toLocaleString()}…</button>}
      {eligible.length > 0 && (approving ? <button className="primary" disabled={!picked.length || busy} onClick={approve}>
        {picked.length ? `Approve ${picked.length} selected` : "Approve selected"}</button>
        : <button disabled={!picked.length} onClick={() => navigate("/actions/new", { state: { deviceIds: picked } })}>{picked.length ? `New action on ${devices(picked.length)}` : "New action on selected"}</button>)}
    </PageHead>
    <div className="filters">
      <input type="search" aria-label="Search devices" placeholder="Name, user, IP, serial, OS or exact tag" value={typed} onChange={e => setTyped(e.target.value)} />
      <select aria-label="Status" value={status} onChange={e => update({ status: e.target.value })}>
        <option value="">All statuses</option><option value="online">Online</option><option value="offline">Offline</option>
        <option value="pending">Pending</option><option value="unpatched">Missing security updates</option><option value="restart">Waiting for a restart</option><option value="lowdisk">Under 10% disk free</option><option value="revoked">Revoked</option>
      </select>
    </div>
    <ErrorNote message={actionError ?? error} />
    {data && (data.items.length === 0 ? <section className="panel empty"><p>No devices match. Change the search or status filter.</p></section> :
      <div className="table-wrap"><table>
        <thead><tr>{eligible.length > 0 && <th><input type="checkbox" aria-label="Select all on this page" checked={picked.length === eligible.length}
          onChange={e => setChosen(e.target.checked ? eligible : [])} /></th>}<th>Name</th><th>Status</th><th>Last seen</th><th>Operating system</th><th>User</th><th>IP address</th><th>Tags</th></tr></thead>
        <tbody>{data.items.map(d => <tr key={d.id}>
          {eligible.length > 0 && <td><input type="checkbox" disabled={!eligible.includes(d.id)} aria-label={`Select ${d.hostname}`} checked={picked.includes(d.id)}
            onChange={e => setChosen(e.target.checked ? [...picked, d.id] : picked.filter(x => x !== d.id))} /></td>}
          <td><Link to={`/devices/${d.id}`}>{d.hostname}</Link>{d.duplicate && <span className="tag warn" title="Another device has the same hardware ID">Possible duplicate</span>}</td>
          <td><Status status={d.status} online={d.online} /></td><td title={when(d.lastSeenAt)}>{ago(d.lastSeenAt)}</td>
          <td>{d.osName} {d.osVersion}</td><td>{d.loggedOnUser}</td><td>{d.lastIp}</td><td><Tags tags={d.tags} /></td></tr>)}</tbody>
      </table></div>)}
    {data && <Pager page={page} total={data.total} size={data.pageSize} go={p => update({ page: String(p) })} />}
    {all && <Dialog title={ready.length ? `Approve ${devices(ready.length)}?` : "Nothing to approve at once"} close={() => setAll(undefined)}>
      {ready.length > 0 && <><p>{allSearch ? `These devices match "${allSearch}".` : "These are all waiting devices."} They can then receive scripts, software and updates.</p>
        <div className="picker-list">{ready.map(d => <div key={d.id}>{d.hostname} <span className="muted">{[d.osName, d.lastIp].filter(Boolean).join(", ")}</span></div>)}</div></>}
      {all.length > ready.length && <p className="notice">Not included: {devices(all.length - ready.length)} with the same hardware ID as another record. Open each one to approve or merge it.</p>}
      {ready.length > 0 ? <Form label={`Approve ${devices(ready.length)}`} cancel={() => setAll(undefined)} submit={approveAll}>{null}</Form>
        : <div className="form-actions"><button onClick={() => setAll(undefined)}>Close</button></div>}</Dialog>}
  </>;
}

const tabs = ["Overview", "Software", "Updates", "Actions"] as const;

export function DeviceDetailPage({ role }: { role: Role }) {
  const { id } = useParams();
  const navigate = useNavigate();
  const { data: d, error, reload } = useApi<DeviceDetail>(`/devices/${id}`, 30);
  const [tab, setTab] = useState<typeof tabs[number]>("Overview");
  const [dialog, setDialog] = useState<"tags" | "revoke" | "delete" | "merge">();
  const [filter, setFilter] = useState("");
  const [actionError, setActionError] = useState<string>();
  if (!d) return <><PageHead title="Device" /><ErrorNote message={error} /></>;
  const operator = role !== "Viewer", admin = role === "Administrator", limited = useContext(Limited);
  const older = d.status === "Revoked" ? undefined : d.duplicates.find(x => Date.parse(x.enrolledAt) < Date.parse(d.enrolledAt));
  const finish = () => { setDialog(undefined); reload(); };
  const software = d.software.filter(s => `${s.name} ${s.publisher ?? ""}`.toLowerCase().includes(filter.toLowerCase()));
  return <>
    <Link className="back" to="/devices">Devices</Link>
    <PageHead title={d.hostname} note={<><Status status={d.status} online={d.online} /> Last seen {ago(d.lastSeenAt).toLowerCase()}</>}>
      {operator && !limited && d.status === "Pending" && <button className="primary" onClick={() =>
        api(`/devices/${id}/approve`, "POST").then(reload, (e: Error) => setActionError(e.message))}>Approve</button>}
      {operator && d.status === "Active" && <button onClick={() => navigate("/actions/new", { state: { deviceIds: [d.id] } })}>New action</button>}
      {operator && <button onClick={() => setDialog("tags")}>Edit tags</button>}
      {admin && d.status !== "Revoked" && <button onClick={() => setDialog("revoke")}>Revoke</button>}
      {admin && <button onClick={() => setDialog("delete")}>Delete</button>}
    </PageHead>
    <ErrorNote message={actionError ?? error} />
    {d.duplicates.length > 0 && <p className="notice">Same hardware ID as {d.duplicates.map((x, i) =>
      <span key={x.id}>{i > 0 && ", "}<Link to={`/devices/${x.id}`}>{x.hostname}</Link></span>)}. {older ? "If this PC was re-imaged, merge the records to keep its history." : "If the PC was re-imaged, open the newer record to merge them."}
      {admin && older && <> <button className="quiet" onClick={() => setDialog("merge")}>Merge records</button></>}</p>}
    <div className="tabs" role="tablist">{tabs.map(t => <button key={t} role="tab" aria-selected={t === tab} onClick={() => setTab(t)}>{t}
      {t === "Software" && ` (${d.software.length})`}</button>)}</div>
    {tab === "Overview" && <div className="columns">
      <Facts title="System" rows={[["Operating system", [d.osName, d.osVersion].filter(Boolean).join(" ")], [d.platform === "Linux" ? "Kernel" : "Build", d.osBuild], ["Architecture", d.architecture],
        ["Domain", d.domain ?? (d.inventoryAt ? "Not joined" : undefined)], ["Signed-in user", d.loggedOnUser], ["Last started", d.bootTime && when(d.bootTime)]]} />
      <Facts title="Hardware" rows={[["Manufacturer", d.manufacturer], ["Model", d.model], ["Serial number", d.serialNumber],
        ["Processor", d.inventory?.cpu && `${d.inventory.cpu}${d.inventory.cpuCores ? ` (${d.inventory.cpuCores} cores)` : ""}`],
        ["Memory", d.inventory?.memoryBytes ? size(d.inventory.memoryBytes) : undefined], ["BIOS", d.inventory?.biosVersion]]} />
      <section className="panel"><h2>Disks</h2>{d.inventory?.disks.length ? d.inventory.disks.map(x => {
        const used = 100 * (1 - x.freeBytes / x.sizeBytes);
        return <div className="disk" key={x.name}><span>{x.name} {x.label}</span><span className="muted">{size(x.freeBytes)} free of {size(x.sizeBytes)}{used > 90 && ", low space"}</span>
          <div className={`meter ${used > 90 ? "critical" : ""}`}><div style={{ width: `${used}%` }} /></div></div>;
      }) : <p className="muted">No inventory yet.</p>}</section>
      <section className="panel"><h2>Network</h2>{d.inventory?.networks.length ? <dl>{d.inventory.networks.map(n =>
        <div key={n.name}><dt>{n.name}</dt><dd>{n.addresses.join(", ")}<br /><span className="muted">{n.macAddress}</span></dd></div>)}</dl> : <p className="muted">No inventory yet.</p>}</section>
      {d.directory && <Facts title="Active Directory" rows={[["Location", d.directory.container], ["Groups", d.directory.groups.join(", ") || "None"],
        ["Account", d.directory.enabled ? "Enabled" : "Disabled"], ["Last used", d.directory.lastLogonAt ? ago(d.directory.lastLogonAt) : "Never"]]} />}
      <Facts title="Management" rows={[["Agent version", d.agentUpdateError ? `${d.agentVersion}. Update to ${d.agentUpdateVersion} failed: ${d.agentUpdateError}` : d.agentVersion], ["Enrolled", when(d.enrolledAt)], ["Enrollment key", d.enrolledWith],
        ["Inventory updated", when(d.inventoryAt)], ["Tags", d.tags.join(", ") || "None"], ["Hardware ID", d.hardwareId]]} />
    </div>}
    {tab === "Software" && <><div className="filters"><input type="search" aria-label="Filter software" placeholder="Filter by name or publisher" value={filter} onChange={e => setFilter(e.target.value)} /></div>
      <div className="table-wrap"><table><thead><tr><th>Name</th><th>Version</th><th>Publisher</th></tr></thead>
        <tbody>{software.map((s, i) => <tr key={i}><td>{s.name}</td><td>{s.version}</td><td>{s.publisher}</td></tr>)}</tbody></table></div></>}
    {tab === "Updates" && <><DevicePatches id={d.id} />{d.platform === "Windows" && <><h2 className="after">Installed, as reported by Windows</h2><div className="table-wrap"><table><thead><tr><th>Update</th><th>Type</th><th>Installed</th></tr></thead>
      <tbody>{d.inventory?.patches.map(p => <tr key={p.id}><td>{p.id}</td><td>{p.description}</td><td>{p.installedOn}</td></tr>)}</tbody></table></div></>}</>}
    {tab === "Actions" && <DeviceActions id={d.id} operator={operator} />}

    {dialog === "tags" && <Dialog title="Edit tags" close={() => setDialog(undefined)}><Form label="Save tags" cancel={() => setDialog(undefined)} submit={async f => {
      await api(`/devices/${id}/tags`, "PUT", { tags: String(f.get("tags")).split(",") }); finish();
    }}><Field label="Tags" hint="Separate tags with commas"><input name="tags" defaultValue={d.tags.join(", ")} autoFocus /></Field></Form></Dialog>}
    {dialog === "merge" && older && <Dialog title={`Merge into ${older.hostname}?`} close={() => setDialog(undefined)}>
      <p>Do this only if both records are the same physical PC. The older record, enrolled {when(older.enrolledAt)} and last seen {ago(older.lastSeenAt).toLowerCase()}, takes over this device's
        name, identity and tags{d.status === "Pending" && ", which also approves it"}. This newer record is removed. This cannot be undone.</p>
      <Form label="Merge records" cancel={() => setDialog(undefined)} submit={async () => {
        await api(`/devices/${id}/merge`, "POST", { intoId: older.id }); setDialog(undefined); navigate(`/devices/${older.id}`);
      }}>{null}</Form></Dialog>}
    {dialog === "revoke" && <Dialog title={`Revoke ${d.hostname}?`} close={() => setDialog(undefined)}><p>The server will stop accepting this device. This cannot be undone. To manage it again, enroll it with a new key.</p>
      <Form label="Revoke device" cancel={() => setDialog(undefined)} submit={async () => { await api(`/devices/${id}/revoke`, "POST"); finish(); }}>{null}</Form></Dialog>}
    {dialog === "delete" && <Dialog title={`Delete ${d.hostname}?`} close={() => setDialog(undefined)}><p>This removes the device and its inventory. Its agent will no longer be accepted. The audit log is kept.</p>
      <Form label="Delete device" cancel={() => setDialog(undefined)} submit={async () => { await api(`/devices/${id}`, "DELETE"); navigate("/devices"); }}>{null}</Form></Dialog>}
  </>;
}

const Facts = ({ title, rows }: { title: string; rows: [string, string | undefined][] }) =>
  <section className="panel"><h2>{title}</h2><dl>{rows.map(([k, v]) => <div key={k}><dt>{k}</dt><dd>{v || <span className="muted">Unknown</span>}</dd></div>)}</dl></section>;
