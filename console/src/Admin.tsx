import { useEffect, useState } from "react";
import { Link } from "react-router";
import { ago, api, download, save, useApi, when, type AuditEntry, type DirectoryStatus, type EnrollmentKey, type DeviceGroup, type Me, type PackageOptions, type Role, type Settings, type AgentStatus, type UserRow } from "./api";
import { AlertSettingsForm, BackupPanel } from "./Monitoring";
import { actionName, Dialog, ErrorNote, Field, Form, PageHead, Tags } from "./ui";

export function Enrollment() {
  const { data, error, reload } = useApi<EnrollmentKey[]>("/enrollment-keys");
  const { data: options, error: optionsError } = useApi<PackageOptions>("/packages/options");
  const { data: directory } = useApi<DirectoryStatus>("/directory");
  const [approval, setApproval] = useState<"person" | "directory" | "none">("person");
  const [creating, setCreating] = useState<"package" | "key">();
  const [continuous, setContinuous] = useState(false);
  const close = () => { setCreating(undefined); setApproval("person"); setContinuous(false); };
  const [config, setConfig] = useState<object>();
  const [revoking, setRevoking] = useState<EnrollmentKey>();
  const state = (k: EnrollmentKey) => k.revokedAt ? "Revoked" : k.expiresAt && Date.parse(k.expiresAt) < Date.now() ? "Expired" : k.maxUses && k.useCount >= k.maxUses ? "Used up" : "Active";
  const architectures = options?.architectures ?? [];
  const kinds: Record<string, string> = { x64: "Windows, Intel and AMD (x64)", arm64: "Windows, Arm (arm64)", "linux-x64": "Linux, Intel and AMD (x64)", "linux-arm64": "Linux, Arm (arm64)" };
  return <>
    <PageHead title="Enrollment" note="An install package adds the agent to new devices. Each package has its own key, which you can revoke here.">
      <button onClick={() => setCreating("key")}>Create key only</button>
      <button className="primary" disabled={!architectures.length} onClick={() => setCreating("package")}>Create install package</button></PageHead>
    <ErrorNote message={error ?? optionsError} />
    {options && !architectures.length && <p className="notice">This server has no agent installers, so it cannot create packages. Reinstall the server from a complete build.</p>}
    {data && (data.length === 0 ? <section className="panel empty"><p>Nothing here yet. Create an install package to add your first devices.</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Name</th><th>State</th><th>Devices</th><th>Approval</th><th>Tags</th><th>Expires</th><th>Created by</th><th /></tr></thead>
        <tbody>{data.map(k => <tr key={k.id}><td>{k.name}</td><td>{state(k)}</td><td>{k.maxUses ? `${k.useCount} of ${k.maxUses}` : `${k.useCount}, no limit`}</td><td>{k.approveFromDirectory ? "By domain match" : k.requireApproval ? "Required" : "Automatic"}</td>
          <td><Tags tags={k.tags} /></td><td>{k.expiresAt ? when(k.expiresAt) : "Never"}</td><td>{k.createdBy}</td>
          <td>{state(k) === "Active" && <button className="quiet" onClick={() => setRevoking(k)}>Revoke</button>}</td></tr>)}</tbody></table></div>)}
    {creating && <Dialog title={creating === "package" ? "Create install package" : "Create enrollment key"} close={close}>
      <Form label={creating === "package" ? "Create and download" : "Create key"} cancel={close} submit={async f => {
      const key = {
        name: f.get("name"), maxUses: Number(f.get("maxUses")), validDays: Number(f.get("validDays")), continuous,
        requireApproval: approval !== "none", approveFromDirectory: approval === "directory", tags: String(f.get("tags")).split(","),
      };
      if (creating === "package") {
        const chosen = f.getAll("architecture").map(String);
        const linux = chosen.length > 0 && chosen.every(a => a.startsWith("linux"));
        await download("/packages", { ...key, architectures: chosen }, linux ? "outrider-agent-linux.tar.gz" : "beacon-agent-package.zip").finally(reload);
      }
      else { setConfig(await api<object>("/enrollment-keys", "POST", key)); reload(); }
      close();
    }}>
      {creating === "package" && <p className="muted">It works with any imaging tool. On Windows, run <code>install.cmd</code> as administrator. On Linux, run <code>sh install.sh</code> as root. To put the agent inside an image, add <code>/image</code> or <code>--image</code>.</p>}
      <Field label="Name"><input name="name" required maxLength={100} autoFocus placeholder="Accounting PCs" /></Field>
      <label className="check"><input type="checkbox" checked={continuous} onChange={e => setContinuous(e.target.checked)} />Continuous key: no end date and no device limit</label>
      {continuous && <p className="muted">For an image or an imaging tool that you use for years. Store the file safely, and revoke the key here if it gets into the wrong hands.</p>}
      {!continuous && <div className="pair"><Field label="Device limit"><input name="maxUses" type="number" min={1} max={10000} defaultValue={10} required /></Field>
        <Field label="Valid for (days)"><input name="validDays" type="number" min={1} max={365} defaultValue={7} required /></Field></div>}
      <Field label="Tags for new devices" hint="Separate tags with commas"><input name="tags" /></Field>
      <fieldset><legend>Approval</legend>
        <label className="check"><input type="radio" name="approval" checked={approval === "person"} onChange={() => setApproval("person")} />Someone approves each device under Devices</label>
        {directory?.connected && <label className="check"><input type="radio" name="approval" checked={approval === "directory"} onChange={() => setApproval("directory")} />Automatic if the PC is in {directory.domain}, otherwise someone approves it</label>}
        <label className="check"><input type="radio" name="approval" checked={approval === "none"} onChange={() => setApproval("none")} />Automatic for every device with this key</label>
        {approval === "directory" && <small className="muted">The PC's name has to match an enabled computer account that no other device uses. Names can be faked.</small>}
        {approval === "none" && <small className="muted">Anyone who gets hold of the key can add a device, which then receives the scripts and software meant for all devices or for groups that it matches.{continuous && " This key never ends, so give only your imaging tool access to it."}</small>}</fieldset>
      {creating === "package" && <fieldset><legend>Systems</legend>{architectures.map(a => <label className="check" key={a}>
        <input type="checkbox" name="architecture" value={a} defaultChecked={a === "x64" || architectures.length === 1} />{kinds[a] ?? a}</label>)}
        <small className="muted">Agent version {options?.agentVersion}</small></fieldset>}
    </Form></Dialog>}
    {config && <Dialog title="Download the agent configuration" close={() => setConfig(undefined)}>
      <p>Put <code>agent-config.json</code> in the agent's data folder. It contains the enrollment key, which is shown only now, so store the file safely.</p>
      <div className="form-actions"><button onClick={() => setConfig(undefined)}>Close</button><button className="primary" onClick={() => save(new Blob([JSON.stringify(config, null, 2)], { type: "application/json" }), "agent-config.json")}>Download file</button></div></Dialog>}
    {revoking && <Dialog title={`Revoke ${revoking.name}?`} close={() => setRevoking(undefined)}><p>No more devices can join with this key. Devices that already joined are not affected.</p>
      <Form label="Revoke key" cancel={() => setRevoking(undefined)} submit={async () => { await api(`/enrollment-keys/${revoking.id}/revoke`, "POST"); setRevoking(undefined); reload(); }}>{null}</Form></Dialog>}
  </>;
}

const RoleSelect = ({ value, change }: { value: Role; change: (role: Role) => void }) => <Field label="Role"><select name="role" value={value} onChange={e => change(e.target.value as Role)}>
  <option value="Viewer">Viewer: can look but not change</option><option value="Operator">Operator: can manage devices and run saved scripts</option>
  <option value="Administrator">Administrator: full access</option></select></Field>;

/** Which devices a viewer or operator may see. */
function Scope({ role, value }: { role: Role; value?: string[] | null }) {
  const { data } = useApi<DeviceGroup[]>("/groups");
  const [some, setSome] = useState(!!value);
  if (role === "Administrator") return <p className="muted">Administrators always manage every device.</p>;
  return <fieldset><legend>Devices</legend>
    <label className="check"><input type="radio" name="scope" value="all" checked={!some} onChange={() => setSome(false)} />All devices</label>
    <label className="check"><input type="radio" name="scope" value="some" checked={some} disabled={!data?.length} onChange={() => setSome(true)} />Only devices in these groups{data?.length === 0 && ". Create a group first"}</label>
    {some && <div className="picker-list">{data?.map(g => <label className="check" key={g.id}><input type="checkbox" name="scopeGroup" value={g.id} defaultChecked={value?.includes(g.id)} />{g.name}</label>)}</div>}</fieldset>;
}
const scopeOf = (f: FormData) => f.get("scope") === "some" ? f.getAll("scopeGroup") : null;

export function Users({ me }: { me: Me }) {
  const { data, error, reload } = useApi<UserRow[]>("/users");
  const [editing, setEditing] = useState<UserRow | "new">();
  const [resetting, setResetting] = useState<UserRow>();
  const [role, setRole] = useState<Role>("Viewer");
  const { data: groups } = useApi<DeviceGroup[]>("/groups");
  const edit = (who: UserRow | "new") => { setRole(who === "new" ? "Viewer" : who.role); setEditing(who); };
  const close = () => setEditing(undefined);
  return <>
    <PageHead title="Users" note="Domain accounts appear here after their first sign-in. Their role comes from their domain group."><button className="primary" onClick={() => edit("new")}>Add user</button></PageHead>
    <ErrorNote message={error} />
    {data && <div className="table-wrap"><table><thead><tr><th>Username</th><th>Type</th><th>Role</th><th>Devices</th><th>State</th><th>Authenticator app</th><th>Last sign-in</th><th /></tr></thead>
      <tbody>{data.map(u => <tr key={u.id}><td>{u.username}</td><td>{u.directory ? "Domain" : "Local"}</td><td>{u.role}</td><td className="wrap">{u.role === "Administrator" || !u.scopeGroupIds ? "All" : groups?.filter(g => u.scopeGroupIds!.includes(g.id)).map(g => g.name).join(", ")}</td><td>{u.disabled ? (u.directory ? "Blocked" : "Disabled") : "Enabled"}</td><td>{u.mfa ? "On" : "Not set up"}</td><td>{ago(u.lastLoginAt)}</td>
        <td>{u.username !== me.username && <><button className="quiet" onClick={() => edit(u)}>Edit</button>{u.mfa && <button className="quiet" onClick={() => setResetting(u)}>Lost phone</button>}</>}</td></tr>)}</tbody></table></div>}
    {resetting && <Dialog title={`Reset the authenticator app of ${resetting.username}?`} close={() => setResetting(undefined)}>
      <p>Until they set up a new phone, their password alone starts the sign-in. Make sure the request really comes from them.</p>
      <Form label="Reset" cancel={() => setResetting(undefined)} submit={async () => { await api(`/users/${resetting.id}/reset-mfa`, "POST"); setResetting(undefined); reload(); }}>{null}</Form></Dialog>}
    {editing === "new" && <Dialog title="Add user" close={close}><Form label="Add user" cancel={close} submit={async f => {
      await api("/users", "POST", { username: f.get("username"), password: f.get("password"), role: f.get("role"), scopeGroupIds: scopeOf(f) }); close(); reload();
    }}><Field label="Username"><input name="username" required autoFocus autoComplete="off" /></Field>
      <Field label="Password" hint="At least 12 characters"><input name="password" type="password" minLength={12} required autoComplete="new-password" /></Field><RoleSelect value={role} change={setRole} /><Scope role={role} /></Form></Dialog>}
    {editing && editing !== "new" && <Dialog title={`Edit ${editing.username}`} close={close}><Form label="Save changes" cancel={close} submit={async f => {
      await api(`/users/${editing.id}`, "PUT", { role: f.get("role"), disabled: f.get("disabled") === "on", newPassword: f.get("password") || null, scopeGroupIds: scopeOf(f) }); close(); reload();
    }}>{editing.directory ? <><p>This account's role and password come from the domain. You can block it from using Outrider.</p><input type="hidden" name="role" value={editing.role} /></> : <><RoleSelect value={role} change={setRole} />
      <Field label="New password" hint="Leave empty to keep the current one"><input name="password" type="password" minLength={12} autoComplete="new-password" /></Field></>}
      <Scope role={role} value={editing.scopeGroupIds} />
      <label className="check"><input type="checkbox" name="disabled" defaultChecked={editing.disabled} />{editing.directory ? "Block this account in Outrider" : "Disable this account"}</label></Form></Dialog>}
  </>;
}

export function SettingsPage() {
  const { data, error, reload } = useApi<Settings>("/settings");
  const [saved, setSaved] = useState(0);
  const number = (f: FormData, name: string) => f.get(name) ? Number(f.get(name)) : null;
  return <>
    <PageHead title="Settings" />
    <ErrorNote message={error} />
    {data && <div className="form-page"><Form label="Save settings" submit={async f => {
      await api("/settings", "PUT", { jobHistoryDays: number(f, "jobs"), auditDays: number(f, "audit"), approvalDevices: number(f, "approval"),
        agentUpdates: f.get("updates") !== "off", agentPilotGroupId: f.get("updates") === "group" ? f.get("pilot") : null, agentPilotDays: number(f, "pilotDays") ?? data.agentPilotDays });
      reload(); setSaved(n => n + 1);
    }}>
      <section className="panel"><h2>Second approval</h2>
        <Field label="Another administrator must approve from this many devices" hint="For actions, software deployments, and questions with a script of your own. The questions that come with Outrider never wait. A deployment that also covers later devices always needs it. Leave empty to turn it off.">
          <input name="approval" type="number" min={1} max={100000} defaultValue={data.approvalDevices ?? ""} /></Field></section>
      <AgentUpdates settings={data} />
      <section className="panel"><h2>History</h2><div className="pair">
        <Field label="Keep results for (days)" hint="Questions, actions, deployments and patching history. Leave empty to keep everything."><input name="jobs" type="number" min={7} max={3650} defaultValue={data.jobHistoryDays ?? ""} /></Field>
        <Field label="Keep the audit log for (days)" hint="At least 365. Leave empty to keep everything."><input name="audit" type="number" min={365} max={3650} defaultValue={data.auditDays ?? ""} /></Field></div></section>
    </Form>{saved > 0 && <p role="status">Settings saved.</p>}
      <AlertSettingsForm />
      <BackupPanel /></div>}
  </>;
}

function AgentUpdates({ settings }: { settings: Settings }) {
  const { data: agents, reload } = useApi<AgentStatus>("/agents", 15);
  const { data: groups } = useApi<DeviceGroup[]>("/groups");
  const [mode, setMode] = useState(!settings.agentUpdates ? "off" : settings.agentPilotGroupId ? "group" : "all");
  const [error, setError] = useState<string>();
  const option = (value: string, text: string) => <label className="check"><input type="radio" name="updates" value={value} checked={mode === value} disabled={value === "group" && !groups?.length} onChange={() => setMode(value)} />{text}</label>;
  return <section className="panel"><h2>Agent updates</h2>
    {agents && <p>{agents.version ? <>This server comes with agent {agents.version}. {agents.current.toLocaleString()} of {agents.total.toLocaleString()} devices run it{agents.updating > 0 && <>, {agents.updating} are updating now</>}.</> : "This server has no agent installers."}
      {agents.manual > 0 && ` ${agents.manual.toLocaleString()} ${agents.manual === 1 ? "device has an agent" : "devices have agents"} older than 0.8.0, which cannot update themselves. Install the new agent there with your usual tool.`}</p>}
    {option("off", "Do not update agents")}{option("group", "Update a test group first, then the others")}{option("all", "Update all devices")}
    {mode === "group" && groups && <div className="pair"><Field label="Test group"><select name="pilot" defaultValue={settings.agentPilotGroupId ?? ""} required><option value="">Choose a group</option>{groups.map(g => <option key={g.id} value={g.id}>{g.name}</option>)}</select></Field>
      <Field label="Days before the others follow" hint="Only if no device of the test group had a problem"><input name="pilotDays" type="number" min={0} max={60} required defaultValue={settings.agentPilotDays} /></Field></div>}
    <p className="muted">A device that cannot reach the server with the new agent goes back to the old one by itself.</p>
    <ErrorNote message={error} />
    {agents && agents.failed.length > 0 && <><h3>Could not be updated</h3><ul>{agents.failed.map(d => <li key={d.id}><Link to={`/devices/${d.id}`}>{d.hostname}</Link>: {d.error}</li>)}</ul>
      <button type="button" onClick={() => api("/agents/retry", "POST").then(() => reload(), (e: Error) => setError(e.message))}>Try again on these devices</button></>}
  </section>;
}

export function Audit() {
  const [rows, setRows] = useState<AuditEntry[]>([]);
  const [more, setMore] = useState(true);
  const [error, setError] = useState<string>();
  const load = (before?: number) => api<AuditEntry[]>(`/audit${before ? `?before=${before}` : ""}`).then(
    next => { setRows(r => before ? [...r, ...next] : next); setMore(next.length === 100); }, (e: Error) => setError(e.message));
  useEffect(() => { void load(); }, []);
  return <>
    <PageHead title="Audit log" />
    <ErrorNote message={error} />
    <div className="table-wrap"><table><thead><tr><th>Time</th><th>Action</th><th>By</th><th>Target</th><th>Detail</th><th>From</th></tr></thead>
      <tbody>{rows.map(a => <tr key={a.id}><td>{when(a.at)}</td><td>{actionName(a)}</td><td>{a.actor}</td><td>{a.target}</td><td>{a.detail}</td><td>{a.ip}</td></tr>)}</tbody></table></div>
    {more && rows.length > 0 && <div className="pager"><button onClick={() => load(rows.at(-1)!.id)}>Load older entries</button></div>}
  </>;
}
