import { useState } from "react";
import { Link } from "react-router";
import { ago, api, useApi, type DirectoryStatus, type PortalRequest, type PortalRequests, type SoftwarePackage, type Target } from "./api";
import { PreviewNote, TargetPicker, usePreview } from "./Targets";
import { Dialog, ErrorNote, Field, Form, Pager } from "./ui";

/** Which people see an app in the self-service portal, and whether someone has to agree first. */
export function OfferDialog({ item, title, close, done }: { item: SoftwarePackage; title: string; close: () => void; done: () => void }) {
  const { offer } = item;
  const { data: directory } = useApi<DirectoryStatus>("/directory");
  const [target, setTarget] = useState<Target>();
  const [start] = useState<Target>(offer.target ?? { all: true });
  const [limited, setLimited] = useState(offer.groups.length > 0);
  const preview = usePreview(target, "portal");
  const save = (offered: boolean, f?: FormData) => api(`/software/${item.id}/offer`, "PUT", {
    offered, target, approval: f?.get("approval") === "yes", groups: limited ? String(f?.get("groups") ?? "").split(/[,;\n]+/).map(g => g.trim()).filter(Boolean) : [] }).then(done);
  const [problem, setProblem] = useState<string>();
  return <Dialog wide title={`${offer.offered ? "Offer of" : "Offer"} ${title}`} close={close}>
    <p>People find offered apps in <strong>Company Apps</strong> in the Start menu of their PC, and install them there without administrator rights. They see the name, version and description.</p>
    <Form label={offer.offered ? "Save" : "Offer"} cancel={close} disabled={!target} submit={async f => {
      if (limited && !String(f.get("groups")).trim()) throw new Error("Enter at least one group, or offer it to everyone.");
      await save(true, f);
    }}>
      <h3>Devices</h3><TargetPicker groups start={start} change={setTarget} /><PreviewNote preview={preview} needs="portal" />
      <h3>People</h3>
      <div className="choices" role="radiogroup" aria-label="People"><label className="check"><input type="radio" name="people" checked={!limited} onChange={() => setLimited(false)} />Everyone who uses these devices</label>
        <label className="check"><input type="radio" name="people" checked={limited} onChange={() => setLimited(true)} disabled={!directory?.connected && !limited} />Members of Active Directory groups</label></div>
      {limited ? <Field label="Groups" hint="Separate several with commas. Members of groups inside them count too. A change of membership shows within about ten minutes.">
        <input name="groups" defaultValue={offer.groups.join(", ")} placeholder="Accounting, Design" autoFocus={!offer.groups.length} /></Field>
        : directory && !directory.connected && <p className="muted">Connect Active Directory to offer apps to its groups.</p>}
      <h3>Approval</h3>
      <div className="choices" role="radiogroup" aria-label="Approval"><label className="check"><input type="radio" name="approval" value="no" defaultChecked={!offer.approval} />Install right away</label>
        <label className="check"><input type="radio" name="approval" value="yes" defaultChecked={offer.approval} />Ask an operator first</label></div>
      {!item.detection && <p className="notice">Outrider cannot tell whether this software is installed, so people may install it again. Edit the software to add a check.</p>}
      {offer.offered && <button type="button" className="quiet" onClick={() => save(false).catch((e: Error) => setProblem(e.message))}>Stop offering it</button>}
      <ErrorNote message={problem} />
    </Form></Dialog>;
}

const results: Record<string, [dot: string, text: string]> = {
  Waiting: ["idle", "Waiting for the device"], Sent: ["active", "Starting"], Running: ["active", "Installing"], Succeeded: ["good", "Installed"], Failed: ["critical", "Failed"],
  NoResult: ["critical", "No result"], Expired: ["idle", "Expired"], Cancelled: ["idle", "Stopped"],
};

export function Requests({ operator, changed }: { operator: boolean; changed: () => void }) {
  const [all, setAll] = useState(false);
  const [page, setPage] = useState(1);
  const [deciding, setDeciding] = useState<{ request: PortalRequest; approve: boolean }>();
  const { data, error, reload } = useApi<PortalRequests>(`/portal/requests?all=${all}&page=${page}`, 10);
  const close = () => { setDeciding(undefined); reload(); changed(); };
  return <>
    <div className="filters"><select aria-label="Show" value={all ? "all" : "waiting"} onChange={e => { setAll(e.target.value === "all"); setPage(1); }}><option value="waiting">Waiting for approval</option><option value="all">All requests</option></select></div>
    <ErrorNote message={error} />
    {data && (data.items.length === 0 ? <section className="panel empty"><p>{all ? "Nobody has asked for an app yet. Offer software from the library first." : "No requests are waiting."}</p></section> :
      <div className="table-wrap"><table><thead><tr><th>App</th><th>Person</th><th>Device</th><th>Asked</th><th>{all ? "Result" : "Reason"}</th>{operator && <th />}</tr></thead>
        <tbody>{data.items.map(r => { const [dot, text] = r.state === "Waiting" ? ["warning", "Waiting for approval"] : r.state === "Declined" ? ["critical", "Declined"] : results[r.result ?? ""] ?? ["idle", "Approved"];
          return <tr key={r.id}><td><strong>{r.packageName}</strong></td><td className="wrap">{r.userName}</td><td><Link to={`/devices/${r.deviceId}`}>{r.hostname}</Link></td><td>{ago(r.requestedAt)}</td>
            <td className="wrap">{all && <div>{r.jobId ? <Link to={`/deployments/${r.jobId}`}><span className="status"><i className={`dot ${dot}`} aria-hidden="true" />{text}</span></Link>
              : <span className="status"><i className={`dot ${dot}`} aria-hidden="true" />{text}</span>}{r.decidedBy && <span className="muted">by {r.decidedBy}</span>}</div>}
              {r.reason ? `“${r.reason}”` : !all && <span className="muted">None given</span>}{r.note && <div className="muted">Answer: {r.note}</div>}</td>
            {operator && <td className="row-actions">{r.state === "Waiting" && <><button className="quiet" onClick={() => setDeciding({ request: r, approve: true })}>Approve</button>
              <button className="quiet" onClick={() => setDeciding({ request: r, approve: false })}>Decline</button></>}</td>}</tr>; })}</tbody></table></div>)}
    {data && <Pager page={page} total={data.total} size={data.pageSize} go={setPage} />}
    {deciding && <Dialog title={`${deciding.approve ? "Approve" : "Decline"} ${deciding.request.packageName}?`} close={close}>
      <p>{deciding.request.userName} asked for it on {deciding.request.hostname}.{deciding.approve ? " It installs there as soon as the device is online." : " They see your answer in the portal."}</p>
      <Form label={deciding.approve ? "Approve and install" : "Decline"} cancel={close} submit={async f => { await api(`/portal/requests/${deciding.request.id}/${deciding.approve ? "approve" : "decline"}`, "POST", { note: f.get("note") }); close(); }}>
        <Field label={deciding.approve ? "Note for the history (optional)" : "Answer to the person (optional)"}><input name="note" maxLength={300} autoFocus /></Field></Form></Dialog>}
  </>;
}
