import { useContext, useCallback, useEffect, useRef, useState } from "react";
import { ago, api, useApi, type DeviceGroup, type DeviceList, type GroupRule, type Platform, type Role, type RuleField, type RuleOperator, type Target, type TargetPreview } from "./api";
import { Dialog, ErrorNote, Field, Form, Limited, PageHead } from "./ui";

const fields: Record<RuleField, [label: string, example: string]> = {
  Name: ["Name", "SALES-"], Platform: ["System", "Linux"], OperatingSystem: ["Operating system", "Windows 11"], Tag: ["Tag", "Office"], Domain: ["Domain", "lab.local"],
  Location: ["AD location", "lab.local/PCs/Sales"], DirectoryGroup: ["AD group", "Pilot PCs"], IpAddress: ["IP address", "192.168.1."],
  Software: ["Installed software", "7-Zip"], Model: ["Model", "OptiPlex"],
};
const operators: Record<RuleOperator, string> = { Is: "is", IsNot: "is not", Contains: "contains", NotContains: "does not contain" };
const ruleText = (rules: GroupRule[]) => rules.map(r => `${fields[r.field][0]} ${operators[r.operator]} "${r.value}"`).join(" and ");
const emptyRule: GroupRule = { field: "Name", operator: "Contains", value: "" };
export const devices = (n: number) => `${n.toLocaleString()} ${n === 1 ? "device" : "devices"}`;

function RuleEditor({ rules, change }: { rules: GroupRule[]; change: (rules: GroupRule[]) => void }) {
  const set = (i: number, part: Partial<GroupRule>) => change(rules.map((r, n) => n === i ? { ...r, ...part } : r));
  return <div className="rules">
    {rules.map((r, i) => <div className="rule" key={i}>
      <select aria-label="Property" value={r.field} onChange={e => set(i, { field: e.target.value as RuleField })}>
        {Object.entries(fields).map(([k, [label]]) => <option key={k} value={k}>{label}</option>)}</select>
      <select aria-label="Condition" value={r.operator} onChange={e => set(i, { operator: e.target.value as RuleOperator })}>
        {Object.entries(operators).map(([k, label]) => <option key={k} value={k}>{label}</option>)}</select>
      <input aria-label="Value" value={r.value} maxLength={200} placeholder={fields[r.field][1]} onChange={e => set(i, { value: e.target.value })} />
      <button type="button" className="quiet" disabled={rules.length === 1} onClick={() => change(rules.filter((_, n) => n !== i))}>Remove</button></div>)}
    <button type="button" disabled={rules.length >= 20} onClick={() => change([...rules, emptyRule])}>Add rule</button>
    <small className="muted">A device has to match every rule.</small>
  </div>;
}

function DevicePicker({ chosen, change }: { chosen: Map<string, string>; change: (chosen: Map<string, string>) => void }) {
  const [search, setSearch] = useState("");
  const [term, setTerm] = useState("");
  useEffect(() => { const t = setTimeout(() => setTerm(search), 250); return () => clearTimeout(t); }, [search]);
  const { data, error } = useApi<DeviceList>(`/devices?${new URLSearchParams({ search: term })}`);
  const found = data?.items.filter(d => d.status === "Active") ?? [];
  const toggle = (id: string, name: string) => {
    const next = new Map(chosen);
    if (!next.delete(id)) next.set(id, name);
    change(next);
  };
  return <div className="picker">
    <input type="search" aria-label="Find devices" placeholder="Find by name, user, IP, serial, OS or exact tag" value={search}
      onChange={e => setSearch(e.target.value)} onKeyDown={e => { if (e.key === "Enter") e.preventDefault(); }} />
    <ErrorNote message={error} />
    <div className="picker-list">{found.map(d => <label className="check" key={d.id}><input type="checkbox" checked={chosen.has(d.id)} onChange={() => toggle(d.id, d.hostname)} />
      {d.hostname}<span className="muted">{d.osName}</span></label>)}
      {data && !found.length && <p className="muted">No active devices match.</p>}</div>
    {data && data.total > data.items.length && <small className="muted">Showing the first {data.items.length} of {data.total.toLocaleString()}. Search to narrow the list.</small>}
    {chosen.size > 0 && <div><strong>{devices(chosen.size)} chosen</strong> <button type="button" className="quiet" onClick={() => change(new Map())}>Clear</button><br />
      {[...chosen].slice(0, 50).map(([id, name]) => <button type="button" className="tag" key={id} title={`Remove ${name}`} onClick={() => toggle(id, name)}>{name} ×</button>)}
      {chosen.size > 50 && <span className="muted">and {(chosen.size - 50).toLocaleString()} more</span>}</div>}
  </div>;
}

type Needs = "software" | "patches" | "portal";
const tooOld = { portal: "0.7, which has no Company Apps. Update the agent there first.", software: "0.5 (0.10 on Linux), which cannot install software. It waits there until the agent is updated.", patches: "0.6 (0.10 on Linux), which cannot check for or install updates. Update the agent there first." };

/** Counts the devices a target matches right now. The result belongs to exactly this target, or is undefined. */
export function usePreview(target: Target | undefined, needs?: Needs, platform?: Platform) {
  const key = target ? JSON.stringify({ target, platform }) : "";
  const [version, setVersion] = useState(0);
  const [state, setState] = useState<{ key: string; data?: TargetPreview; error?: string }>({ key: "" });
  useEffect(() => {
    if (!key) return;
    let current = true;
    const timer = setTimeout(() => api<TargetPreview>("/targets/preview", "POST", { ...JSON.parse(key), software: needs === "software", patches: needs === "patches", portal: needs === "portal" }).then(
      data => { if (current) setState({ key, data }); }, (e: Error) => { if (current) setState({ key, error: e.message }); }), 300);
    return () => { current = false; clearTimeout(timer); };
  }, [key, version, needs]);
  const again = useCallback(() => setVersion(v => v + 1), []);
  return { ...(key && state.key === key ? { data: state.data, error: state.error } : {}), again };
}

export function PreviewNote({ preview, needs, platform }: { preview: { data?: TargetPreview; error?: string }; needs?: Needs; platform?: Platform }) {
  const p = preview.data;
  if (!p) return <ErrorNote message={preview.error} />;
  return <div className="preview" role="status"><p><strong>{p.count === 0 ? `No active ${platform ? `${platform} ` : ""}devices match` : `${devices(p.count)}, ${p.online.toLocaleString()} online now`}</strong>
    {p.count > 0 && <span className="muted">: {p.sample.join(", ")}{p.count > p.sample.length && ` and ${(p.count - p.sample.length).toLocaleString()} more`}</span>}</p>
    {platform && p.count > 0 && <p className="muted">Only {platform} devices count here.</p>}
    {p.outdated > 0 && <p className="notice">{devices(p.outdated)} {p.outdated === 1 ? "has" : "have"} an agent older than {needs ? tooOld[needs] : "0.4, which cannot receive questions or actions. Update the agent there first."}</p>}</div>;
}

type Mode = "group" | "rules" | "devices" | "all";

/** Lets someone say which devices something is for. Nothing is preselected unless they came here with devices in hand. */
export function TargetPicker({ initial: seed, start, change, groups }: { initial?: string[]; start?: Target; change: (target: Target | undefined) => void; groups: boolean }) {
  const { data: list } = useApi<DeviceGroup[]>("/groups");
  // The server also sends the parts that are not set, as null.
  const saved = (start ?? {}) as { all?: boolean; groupId?: string | null; deviceIds?: string[] | null; rules?: GroupRule[] | null };
  const [initial] = useState(seed ?? (saved.deviceIds ?? undefined));
  const [mode, setMode] = useState<Mode | undefined>(initial ? "devices" : saved.groupId ? "group" : saved.rules ? "rules" : saved.all ? "all" : groups ? undefined : "rules");
  const [group, setGroup] = useState(saved.groupId ?? "");
  const [rules, setRules] = useState(saved.rules ?? [emptyRule]);
  const [chosen, setChosen] = useState<Map<string, string>>();
  const [error, setError] = useState<string>();
  const report = useRef(change);
  report.current = change;
  useEffect(() => {
    if (!initial?.length) return setChosen(new Map());
    let current = true;
    api<TargetPreview>("/targets/preview", "POST", { target: { deviceIds: initial } }).then(
      p => { if (current) setChosen(new Map(p.devices?.map(d => [d.id, d.hostname]))); }, (e: Error) => { if (current) setError(e.message); });
    return () => { current = false; };
  }, [initial]);
  useEffect(() => {
    report.current(mode === "all" ? { all: true } : mode === "group" && group ? { groupId: group }
      : mode === "rules" && rules.every(r => r.value.trim()) ? { rules } : mode === "devices" && chosen?.size ? { deviceIds: [...chosen.keys()] } : undefined);
  }, [mode, group, rules, chosen]);
  const modes: [Mode, string][] = groups ? [["group", "A group"], ["rules", "Devices that match rules"], ["devices", "Chosen devices"], ["all", "All devices"]]
    : [["rules", "Devices that match rules"], ["devices", "Chosen devices"]];
  return <>
    <div className="choices" role="radiogroup" aria-label="Devices">{modes.map(([m, label]) =>
      <label className="check" key={m}><input type="radio" name="target-mode" checked={mode === m} onChange={() => setMode(m)} />{label}</label>)}</div>
    {mode === "group" && (list?.length === 0 ? <p className="muted">There are no groups yet. Create one under Groups, or use rules.</p> :
      <select aria-label="Group" value={group} onChange={e => setGroup(e.target.value)}><option value="">Choose a group</option>
        {list?.map(g => <option key={g.id} value={g.id}>{g.name} ({g.count.toLocaleString()})</option>)}</select>)}
    {mode === "rules" && <RuleEditor rules={rules} change={setRules} />}
    {mode === "devices" && (chosen ? <DevicePicker chosen={chosen} change={setChosen} /> : <ErrorNote message={error} />)}
  </>;
}

function GroupDialog({ group, devices: initial, close, done }: { group?: DeviceGroup; devices?: string[]; close: () => void; done: () => void }) {
  const start = group && !group.rules ? group.deviceIds : initial;
  const [target, setTarget] = useState<Target>();
  const [rules, setRules] = useState(group?.rules ?? undefined);
  const value: Target | undefined = rules ? (rules.every(r => r.value.trim()) ? { rules } : undefined) : target;
  const preview = usePreview(value);
  return <Dialog wide title={group ? `Edit ${group.name}` : "New group"} close={close}>
    <Form label="Save group" cancel={close} disabled={!value} submit={async f => {
      await api(group ? `/groups/${group.id}` : "/groups", group ? "PUT" : "POST", { name: f.get("name"), description: f.get("description"), ...value });
      done();
    }}>
      <div className="pair"><Field label="Name"><input name="name" required maxLength={100} defaultValue={group?.name} autoFocus /></Field>
        <Field label="Description (optional)"><input name="description" maxLength={300} defaultValue={group?.description} /></Field></div>
      {rules ? <RuleEditor rules={rules} change={setRules} /> : <TargetPicker groups={false} initial={start} change={setTarget} />}
      <PreviewNote preview={preview} />
    </Form></Dialog>;
}
export const NewGroup = ({ deviceIds, close }: { deviceIds: string[]; close: (saved: boolean) => void }) =>
  <GroupDialog devices={deviceIds} close={() => close(false)} done={() => close(true)} />;

export function Groups({ role }: { role: Role }) {
  const { data, error, reload } = useApi<DeviceGroup[]>("/groups", 30);
  const [editing, setEditing] = useState<DeviceGroup | "new">();
  const [deleting, setDeleting] = useState<DeviceGroup>();
  const operator = !useContext(Limited) && role !== "Viewer";
  return <>
    <PageHead title="Groups" note="Groups name the devices that questions, actions and software are for. Groups with rules keep themselves up to date.">
      {operator && <button className="primary" onClick={() => setEditing("new")}>New group</button>}</PageHead>
    <ErrorNote message={error} />
    {data && (data.length === 0 ? <section className="panel empty"><p>No groups yet.{operator && " Create one from rules, such as a tag or an operating system, or by choosing devices."}</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Name</th><th>Devices</th><th>Members</th><th>Changed</th>{operator && <th />}</tr></thead>
        <tbody>{data.map(g => <tr key={g.id}><td><strong>{g.name}</strong>{g.description && <><br /><span className="muted">{g.description}</span></>}</td><td>{g.count.toLocaleString()}</td>
          <td className="wrap">{g.rules ? ruleText(g.rules) : "Chosen by hand"}</td><td>{ago(g.updatedAt)} by {g.updatedBy}</td>
          {operator && <td className="row-actions"><button className="quiet" onClick={() => setEditing(g)}>Edit</button><button className="quiet" onClick={() => setDeleting(g)}>Delete</button></td>}</tr>)}</tbody></table></div>)}
    {editing && <GroupDialog group={editing === "new" ? undefined : editing} close={() => setEditing(undefined)} done={() => { setEditing(undefined); reload(); }} />}
    {deleting && <Dialog title={`Delete ${deleting.name}?`} close={() => setDeleting(undefined)}><p>Only the group is removed. Its devices, and actions and deployments already started for it, are not affected. Deployments no longer pick up later devices through it.</p>
      <Form label="Delete group" cancel={() => setDeleting(undefined)} submit={async () => { await api(`/groups/${deleting.id}`, "DELETE"); setDeleting(undefined); reload(); }}>{null}</Form></Dialog>}
  </>;
}
