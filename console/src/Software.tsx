import { useContext, useRef, useState } from "react";
import { Link, useLocation, useNavigate, useParams, useSearchParams } from "react-router";
import { ago, api, bytes, upload, useApi, type Detection, type DetectionKind, type Platform, type Role, type PortalRequests, type SoftwarePackage, type Target } from "./api";
import { JobTable } from "./Jobs";
import { OfferDialog, Requests } from "./SelfService";
import { devices, PreviewNote, TargetPicker, usePreview } from "./Targets";
import { Dialog, ErrorNote, Field, Form, Limited, PageHead } from "./ui";

const title = (p: SoftwarePackage) => `${p.name} ${p.version}`.trim();

export function SoftwarePage({ role }: { role: Role }) {
  const [params, setParams] = useSearchParams();
  const tab = params.get("tab") ?? "library", deployments = tab === "deployments", requests = tab === "requests";
  const { data: portal, reload: recount } = useApi<PortalRequests>("/portal/requests", 15);
  const [offering, setOffering] = useState<SoftwarePackage>();
  const { data, error, reload } = useApi<SoftwarePackage[]>("/software", 30);
  const [editing, setEditing] = useState<SoftwarePackage | "new">();
  const [deleting, setDeleting] = useState<SoftwarePackage>();
  const admin = role === "Administrator", operator = role !== "Viewer";
  return <>
    <PageHead title="Software" note="Install, update and remove software on chosen devices, now or at a set time.">
      {admin && tab === "library" && <button className="primary" onClick={() => setEditing("new")}>Add software</button>}</PageHead>
    <div className="tabs" role="tablist"><button role="tab" aria-selected={!deployments && !requests} onClick={() => setParams({}, { replace: true })}>Library</button>
      <button role="tab" aria-selected={deployments} onClick={() => setParams({ tab: "deployments" }, { replace: true })}>Deployments</button>
      <button role="tab" aria-selected={requests} onClick={() => setParams({ tab: "requests" }, { replace: true })}>Requests{portal?.waiting ? ` (${portal.waiting})` : ""}</button></div>
    {requests ? <Requests operator={operator} changed={recount} /> : deployments ? <JobTable kind="Deployment" /> : <>
      <ErrorNote message={error} />
      {data && (data.length === 0 ? <section className="panel empty"><p>The library is empty.{admin && " Add an installer to deploy it to devices."}</p></section> :
        <div className="table-wrap"><table><thead><tr><th>Name</th><th>Version</th><th>System</th><th>File</th><th>Open deployments</th><th>Changed</th>{operator && <th />}</tr></thead>
          <tbody>{data.map(p => <tr key={p.id}><td><strong>{p.name}</strong>{p.description && <><br /><span className="muted">{p.description}</span></>}</td><td>{p.version}{p.offer.offered && <><br /><span className="tag" title="People can install it from Company Apps in the Start menu">{p.offer.approval ? "Offered, with approval" : "Offered"}</span></>}</td>
            <td>{p.platform}</td><td className="wrap">{p.fileName ? <>{p.fileName} <span className="muted">{bytes(p.fileSize)}</span></> : <span className="muted">Command only</span>}</td>
            <td>{p.openDeployments || ""}</td><td>{ago(p.updatedAt)} by {p.updatedBy}</td>
            {operator && <td className="row-actions"><Link className="button quiet" to={`/software/${p.id}/deploy`}>Deploy</Link>
              {p.canUninstall && <Link className="button quiet" to={`/software/${p.id}/deploy?uninstall=1`}>Uninstall</Link>}
              {admin && <>{p.platform === "Windows" && <button className="quiet" onClick={() => setOffering(p)}>Offer</button>}<button className="quiet" onClick={() => setEditing(p)}>Edit</button><button className="quiet" onClick={() => setDeleting(p)}>Delete</button></>}</td>}</tr>)}</tbody></table></div>)}</>}
    {editing && <PackageDialog item={editing === "new" ? undefined : editing} close={() => setEditing(undefined)} done={() => { setEditing(undefined); reload(); }} />}
    {offering && <OfferDialog item={offering} title={title(offering)} close={() => setOffering(undefined)} done={() => { setOffering(undefined); reload(); }} />}
    {deleting && <Dialog title={`Delete ${title(deleting)}?`} close={() => setDeleting(undefined)}>
      <p>It is removed from the library, not from devices.{deleting.openDeployments > 0 && ` Its ${deleting.openDeployments === 1 ? "open deployment continues" : `${deleting.openDeployments} open deployments continue`}; stop them separately if needed.`}</p>
      <Form label="Delete" cancel={() => setDeleting(undefined)} submit={async () => { await api(`/software/${deleting.id}`, "DELETE"); setDeleting(undefined); reload(); }}>{null}</Form></Dialog>}
  </>;
}

/** Silent commands that usually work for a type of file. */
function suggest(file: string, platform: Platform): [install: string, uninstall: string] {
  const type = file.slice(file.lastIndexOf(".") + 1).toLowerCase();
  if (platform === "Linux") return type === "deb" ? [`apt-get install -y -o DPkg::Lock::Timeout=600 "./${file}"`, `apt-get remove -y -o DPkg::Lock::Timeout=600 ${file.split("_")[0]}`]
    : type === "rpm" ? [`dnf install -y "./${file}"`, `dnf remove -y ${file.replace(/-[^-]+-[^-]+$/, "")}`]
    : ["gz", "tgz", "tar", "zip"].includes(type) ? ["sh ./install.sh", ""] : type === "sh" ? [`bash "./${file}"`, ""] : [`"./${file}"`, ""];
  return type === "msi" ? [`msiexec.exe /i "${file}" /qn /norestart /l*v install.log`, `msiexec.exe /x "${file}" /qn /norestart /l*v uninstall.log`]
    : type === "msu" ? [`wusa.exe "${file}" /quiet /norestart`, ""]
    : type === "ps1" ? [`powershell.exe -NoProfile -ExecutionPolicy Bypass -File "${file}"`, ""]
    : type === "zip" ? ["setup.exe /S", ""] : [`"${file}" /S`, ""];
}

type Checks = Record<DetectionKind, [label: string, hint: string, example: string]>;
const windowsChecks: Checks = {
  Program: ["A program in Windows' list of installed apps", "The name as shown on a device's Software tab. Use * for any text, for example for a version number in the name.", "7-Zip*"],
  File: ["A file or folder", "Variables such as %ProgramFiles% are allowed.", "%ProgramFiles%\\7-Zip\\7z.exe"],
  Script: ["A PowerShell script", "Exit code 0 means installed. Anything else means not installed.", ""],
};
const linuxChecks: Checks = {
  Program: ["An installed package", "The package name as shown on a device's Software tab. Use * for any text.", "nginx"],
  File: ["A file or folder", "The full path. The version cannot be checked this way.", "/opt/tool/bin/tool"],
  Script: ["A shell script", "Exit code 0 means installed. Anything else means not installed.", ""],
};

function PackageDialog({ item, close, done }: { item?: SoftwarePackage; close: () => void; done: () => void }) {
  const [file, setFile] = useState<{ name: string; size: number; sha256?: string; sent: number; error?: string } | undefined>(
    item?.fileName ? { name: item.fileName, size: item.fileSize, sha256: item.sha256, sent: item.fileSize } : undefined);
  const [install, setInstall] = useState(item?.installCommand ?? "");
  const [uninstall, setUninstall] = useState(item?.uninstallCommand ?? "");
  const [platform, setPlatform] = useState<Platform>(item?.platform ?? "Windows");
  const linux = platform === "Linux", checks = linux ? linuxChecks : windowsChecks;
  const [kind, setKind] = useState<DetectionKind | "">(item ? item.detection?.kind ?? "" : "Program");
  const running = useRef<AbortController>(undefined);
  const leave = () => { running.current?.abort(); close(); };
  function change(next: Platform) {
    if (file) {
      const before = suggest(file.name, platform), after = suggest(file.name, next);
      if (install === before[0]) setInstall(after[0]);
      if (uninstall === before[1]) setUninstall(after[1]);
    }
    setPlatform(next);
  }
  async function choose(chosen: File) {
    running.current?.abort();
    const mine = running.current = new AbortController();
    const [i, u] = suggest(chosen.name, platform), [oldI, oldU] = file ? suggest(file.name, platform) : ["", ""];
    // Only untouched suggestions are replaced; something typed by hand stays.
    if (!install || install === oldI) setInstall(i);
    if (!uninstall || uninstall === oldU) setUninstall(u);
    const base = { name: chosen.name, size: chosen.size, sent: 0 };
    setFile(base);
    try {
      const { sha256 } = await upload(chosen, sent => { if (!mine.signal.aborted) setFile({ ...base, sent }); }, mine.signal);
      if (!mine.signal.aborted) setFile({ ...base, sent: chosen.size, sha256 });
    } catch (e) { if (!mine.signal.aborted) setFile({ ...base, error: (e as Error).message }); }
  }
  const uploading = !!file && !file.sha256;
  return <Dialog wide title={item ? `Edit ${title(item)}` : "Add software"} close={leave}>
    <Form label={uploading && !file.error ? "Uploading…" : "Save"} cancel={leave} disabled={uploading} submit={async f => {
      const text = (name: string) => String(f.get(name) ?? "").trim() || undefined;
      const detection: Detection | undefined = kind ? { kind, value: text("detect") ?? "", minimumVersion: linux && kind === "File" ? undefined : text("minimum") } : undefined;
      const codes = (text("codes") ?? "").split(/[\s,;]+/).filter(Boolean).map(Number);
      if (codes.some(c => !Number.isInteger(c))) throw new Error("Exit codes must be whole numbers.");
      await api(item ? `/software/${item.id}` : "/software", item ? "PUT" : "POST", {
        platform, name: text("name"), version: text("version"), description: text("description"), fileName: file?.name, sha256: file?.sha256,
        installCommand: install, uninstallCommand: uninstall, detection, successCodes: codes, timeoutMinutes: Number(f.get("timeout")),
      });
      done();
    }}>
      <Field label="For" hint={item ? "This cannot change. Add another entry for the other system." : undefined}><select value={platform} disabled={!!item} onChange={e => change(e.target.value as Platform)}><option>Windows</option><option>Linux</option></select></Field>
      <div className="field"><span>Installer{linux && " (optional)"}</span>
        <div className="file"><label className="button">{file ? "Replace file" : "Choose file"}<input type="file" onChange={e => { const c = e.target.files?.[0]; e.target.value = ""; if (c) void choose(c); }} /></label>
          {file && <><span className="wrap">{file.name} <span className="muted">{bytes(file.size)}{uploading && !file.error && `, ${Math.floor(100 * file.sent / Math.max(file.size, 1))}% uploaded`}</span></span>
            <button type="button" className="quiet" onClick={() => { running.current?.abort(); setFile(undefined); }}>Remove</button></>}</div>
        {uploading && !file.error && <div className="meter" role="progressbar" aria-label="Upload" aria-valuenow={Math.floor(100 * file.sent / Math.max(file.size, 1))}><div style={{ width: `${100 * file.sent / Math.max(file.size, 1)}%` }} /></div>}
        <ErrorNote message={file?.error} />
        <small className="muted">{linux ? "A deb, rpm, script or program. A tar.gz, tar or zip is unpacked on the device first. Without a file, only the command runs, such as apt-get install -y nginx."
          : "MSI, EXE or script. For an installer with several files, choose a zip; it is unpacked on the device first. Without a file, only the command runs."}</small></div>
      <div className="pair"><Field label="Name"><input name="name" required maxLength={100} defaultValue={item?.name} /></Field>
        <Field label="Version"><input name="version" maxLength={50} defaultValue={item?.version} /></Field></div>
      <Field label="Description (optional)"><input name="description" maxLength={300} defaultValue={item?.description} /></Field>
      <Field label="Install command" hint={linux ? "Runs as root in bash, in the folder with the file. Nobody can answer its questions. Packages can also come from the sources that are set up on the device."
        : "Runs as SYSTEM in the folder with the file. It must be silent, because nobody sees its windows. The suggested switch for EXE files is common but not universal, so check the vendor's instructions."}>
        <input className="mono" required maxLength={2000} spellCheck={false} value={install} onChange={e => setInstall(e.target.value)} /></Field>
      <Field label="Uninstall command (optional)" hint="The file is only downloaded for this if the command names it."><input className="mono" maxLength={2000} spellCheck={false} value={uninstall} onChange={e => setUninstall(e.target.value)} /></Field>
      <Field label="How to tell that it is installed" hint={kind ? undefined : "Devices will run the installer even if the software is already there."}>
        <select value={kind} onChange={e => setKind(e.target.value as DetectionKind | "")}>{(Object.keys(checks) as DetectionKind[]).map(k => <option key={k} value={k}>{checks[k][0]}</option>)}
          <option value="">Do not check, trust the exit code</option></select></Field>
      {kind && <div className={kind === "Script" ? undefined : "pair"} key={kind}><Field label={kind === "Script" ? "Script" : kind === "File" ? "Path" : linux ? "Package name" : "Program name"} hint={checks[kind][1]}>
        {kind === "Script" ? <textarea name="detect" required rows={5} maxLength={20000} spellCheck={false} defaultValue={item?.detection?.kind === kind ? item.detection.value : ""} />
          : <input name="detect" required maxLength={300} placeholder={checks[kind][2]} defaultValue={item?.detection?.kind === kind ? item.detection.value : ""} />}</Field>
        {kind !== "Script" && !(linux && kind === "File") && <Field label="Lowest version (optional)" hint="An older version counts as not installed, so it is updated."><input name="minimum" maxLength={50} placeholder="25.01" defaultValue={item?.detection?.minimumVersion} /></Field>}</div>}
      <div className="pair"><Field label="Time limit (minutes)"><input name="timeout" type="number" required min={1} max={240} defaultValue={item?.timeoutMinutes ?? 60} /></Field>
        <Field label="Further exit codes that mean success" hint={linux ? "0 always does. Separate codes with commas." : "0, 3010 and 1641 always do. Separate codes with commas."}><input name="codes" defaultValue={item?.successCodes.join(", ")} /></Field></div>
    </Form></Dialog>;
}

const lifetimes: [minutes: number, label: string][] = [[480, "8 hours"], [1440, "1 day"], [10080, "7 days"], [43200, "30 days"], [129600, "90 days"], [388800, "270 days"]];

export function Deploy() {
  const { id } = useParams();
  const [params] = useSearchParams();
  const uninstall = params.has("uninstall");
  const navigate = useNavigate();
  const [seed] = useState((useLocation().state as { deviceIds?: string[] } | null)?.deviceIds);
  const { data, error } = useApi<SoftwarePackage[]>("/software");
  const item = data?.find(p => p.id === id);
  const [target, setTarget] = useState<Target>();
  const [ongoing, setOngoing] = useState(false);
  const [later, setLater] = useState(false);
  const [confirm, setConfirm] = useState<{ count: number; text: string; request: { startsAt?: string; ongoing: boolean } }>();
  const preview = usePreview(target, "software", item?.platform);
  const count = preview.data?.count ?? 0;
  const fixed = useContext(Limited) || !target || "deviceIds" in target;
  const future = ongoing && !fixed;
  if (!item) return <><Link className="back" to="/software">Software</Link><PageHead title="Deploy" /><ErrorNote message={error ?? (data && "This software is no longer in the library.")} /></>;
  const verb = uninstall ? "Uninstall" : "Install", heading = `${verb} ${title(item)}`;
  const close = () => { setConfirm(undefined); preview.again(); };
  return <>
    <Link className="back" to="/software">Software</Link>
    <PageHead title={heading} note={item.description} />
    <div className="form-page"><Form label="Review" disabled={!preview.data || !(count || future)} submit={async f => {
      const number = (name: string) => f.get(name) ? Number(f.get(name)) : undefined;
      setConfirm({ count, text: preview.data!.text, request: {
        packageId: item.id, uninstall, target, expectedDevices: count, startsAt: later ? new Date(String(f.get("startsAt"))).toISOString() : undefined, expiresMinutes: number("expires"),
        maxConcurrent: number("maxConcurrent"), stopAfterFailures: number("stopAfterFailures"), retries: number("retries") ?? 0, ongoing: future,
      } as { startsAt?: string; ongoing: boolean } });
    }}>
      <section className="panel"><h2>Devices</h2><TargetPicker groups initial={seed} change={setTarget} /><PreviewNote preview={preview} needs="software" platform={item.platform} />
        {!fixed && <label className="check after"><input type="checkbox" checked={ongoing} onChange={e => setOngoing(e.target.checked)} />Also include devices that match later, such as newly imaged {item.platform === "Linux" ? "machines" : "PCs"}</label>}</section>
      <section className="panel"><h2>Time</h2>
        <div className="choices" role="radiogroup" aria-label="Start"><label className="check"><input type="radio" name="when" checked={!later} onChange={() => setLater(false)} />Start now</label>
          <label className="check"><input type="radio" name="when" checked={later} onChange={() => setLater(true)} />Start at a set time</label></div>
        {later && <Field label="Start" hint="In the time zone of this browser."><input type="datetime-local" name="startsAt" required /></Field>}
        <Field label="Keep it open for" hint="Offline devices receive it if they come back within this time.">
          <select name="expires" defaultValue={10080}>{lifetimes.map(([m, label]) => <option key={m} value={m}>{label}</option>)}</select></Field></section>
      <section className="panel"><h2>Limits</h2>
        <div className="pair"><Field label="Devices at the same time" hint="Leave empty for no limit. A low number protects the network."><input name="maxConcurrent" type="number" min={1} max={10000} defaultValue={50} /></Field>
          <Field label="Stop after this many failed devices" hint="Leave empty to continue regardless"><input name="stopAfterFailures" type="number" min={1} max={10000} /></Field></div>
        <Field label="If it fails on a device"><select name="retries" defaultValue={1}><option value={0}>Do not try again</option><option value={1}>Try once more after 30 minutes</option>
          <option value={3}>Try up to 3 more times, 30 minutes apart</option></select></Field></section>
    </Form></div>
    {confirm && <Dialog title={confirm.count ? `${verb} on ${devices(confirm.count)}?` : "Start this deployment?"} close={close}>
      <p><strong>{title(item)}</strong> will be {uninstall ? "removed from" : "installed on"} the chosen devices. Target: {confirm.text}.{confirm.request.ongoing && " Devices that match later are included too."}</p>
      <p>{confirm.request.startsAt ? `It starts ${new Date(confirm.request.startsAt).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" })}.` : "Online devices start within a minute or two."} Users are not asked first, and a program they have open may close. Outrider does not restart devices for this.</p>
      <Form label={confirm.count ? `${verb} on ${devices(confirm.count)}` : "Start"} cancel={close} submit={async () => navigate(`/deployments/${(await api<{ id: string }>("/deployments", "POST", confirm.request)).id}`, { replace: true })}>{null}</Form></Dialog>}
  </>;
}
