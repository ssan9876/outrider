import { useEffect, useState } from "react";
import { Link, useSearchParams } from "react-router";
import { ago, api, ApiError, useApi, when, type DirectoryCertificate, type DirectoryComputers, type DirectorySettings, type DirectoryStatus } from "./api";
import { Dialog, ErrorNote, Field, Form, PageHead } from "./ui";

const states: Record<string, { label: string; note: string }> = {
  missing: { label: "No agent", note: "In use, but without the Outrider agent. Install it on these." },
  managed: { label: "Has agent", note: "The agent is installed and reports the same name and domain." },
  stale: { label: "Not in use", note: "No agent, and no sign-in to the domain for 60 days. These may be old records you can clean up in Active Directory." },
  disabled: { label: "Disabled", note: "No agent, and the computer account is disabled." },
};

export function DirectoryPage({ admin }: { admin: boolean }) {
  const { data: status, error, reload } = useApi<DirectoryStatus>("/directory", 30);
  const [version, setVersion] = useState(0);
  const [editing, setEditing] = useState(false);
  const [notice, setNotice] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [syncError, setSyncError] = useState<string>();
  const changed = () => { reload(); setVersion(v => v + 1); };
  const sync = () => {
    setBusy(true);
    setSyncError(undefined);
    api("/directory/sync", "POST").catch((e: Error) => setSyncError(e.message)).finally(() => { setBusy(false); changed(); });
  };
  if (!status) return <><PageHead title="Active Directory" /><ErrorNote message={error} /></>;
  return <>
    <PageHead title="Active Directory" note={status.connected && <>{status.domain}, synced {ago(status.lastSyncAt).toLowerCase()}</>}>
      {admin && status.connected && <><button onClick={() => setEditing(true)}>Settings</button>
        <button className="primary" disabled={busy} onClick={sync}>{busy ? "Syncing…" : "Sync now"}</button></>}
    </PageHead>
    <ErrorNote message={error} />
    {notice && <p className="notice" role="status">{notice}</p>}
    {status.connected ? <>
      {(syncError ?? status.lastError) && <p className="notice" role="alert">The last sync failed: {syncError ?? status.lastError} The list below may be out of date.</p>}
      <Computers key={version} /></>
      : <section className="panel empty"><h2>No domain connected</h2>
        <p>Connect a domain to sign in with domain accounts, find computers without the agent, and approve new devices automatically. Outrider only reads from the domain.</p>
        {admin && <button className="primary" onClick={() => setEditing(true)}>Connect a domain</button>}</section>}
    {editing && <Settings close={() => setEditing(false)} connected={status.connected} done={message => { setEditing(false); setNotice(message); changed(); }} />}
  </>;
}

function Computers() {
  const [params, setParams] = useSearchParams();
  const state = params.get("state") ?? "missing";
  const [search, setSearch] = useState("");
  const [term, setTerm] = useState("");
  const [page, setPage] = useState(1);
  useEffect(() => { const t = setTimeout(() => { setTerm(search); setPage(1); }, 250); return () => clearTimeout(t); }, [search]);
  const { data, error } = useApi<DirectoryComputers>(`/directory/computers?${new URLSearchParams({ state, search: term, page: String(page) })}`, 60);
  const [counts, setCounts] = useState<Record<string, number>>({});
  useEffect(() => { if (data) setCounts(data.counts); }, [data]);
  const pages = data ? Math.max(1, Math.ceil(data.total / data.pageSize)) : 1;
  return <>
    <div className="tabs" role="tablist">{Object.entries(states).map(([key, s]) => <button key={key} role="tab" aria-selected={key === state}
      onClick={() => { setParams({ state: key }, { replace: true }); setPage(1); }}>{s.label} ({(counts[key] ?? 0).toLocaleString()})</button>)}</div>
    <p className="muted">{states[state]?.note}</p>
    <div className="filters"><input type="search" aria-label="Search computers" placeholder="Name, OU or operating system" value={search} onChange={e => setSearch(e.target.value)} /></div>
    <ErrorNote message={error} />
    {data && (data.items.length === 0 ? <section className="panel empty"><p>{term ? "No computers match this search." : "No computers here."}</p></section> :
      <div className="table-wrap"><table><thead><tr><th>Name</th><th>Location</th><th>Operating system</th><th>Last used</th></tr></thead>
        <tbody>{data.items.map(c => <tr key={c.id}><td>{c.deviceId ? <Link to={`/devices/${c.deviceId}`}>{c.name}</Link> : c.name}{c.domainController && <> <span className="tag">Domain controller</span></>}</td>
          <td>{c.container}</td><td>{c.osName}</td><td title="Windows updates this date only every 9 to 14 days">{c.lastLogonAt ? ago(c.lastLogonAt) : "Never"}</td></tr>)}</tbody></table></div>)}
    {pages > 1 && <div className="pager"><button disabled={page <= 1} onClick={() => setPage(page - 1)}>Previous</button><span>Page {page} of {pages}</span>
      <button disabled={page >= pages} onClick={() => setPage(page + 1)}>Next</button></div>}
  </>;
}

const text = (data: FormData, name: string) => String(data.get(name) ?? "").trim();

function Settings({ close, connected, done }: { close: () => void; connected: boolean; done: (message?: string) => void }) {
  const [current, setCurrent] = useState<DirectorySettings>();
  const [ready, setReady] = useState(!connected);
  const [loadError, setLoadError] = useState<string>();
  const [server, setServer] = useState("");
  const [certificate, setCertificate] = useState<DirectoryCertificate>();
  const [step, setStep] = useState<"server" | "certificate" | "account" | "disconnect">("server");
  useEffect(() => {
    if (connected) api<DirectorySettings>("/directory/settings").then(s => { setCurrent(s); setServer(s.server); setReady(true); }, (e: ApiError) => setLoadError(e.message));
  }, [connected]);
  if (!ready) return loadError ? <Dialog title="Domain settings" close={close}><ErrorNote message={loadError} /><div className="form-actions"><button onClick={close}>Close</button></div></Dialog> : null;

  if (step === "disconnect") return <Dialog title="Disconnect the domain?" close={close}>
    <p>Domain accounts can no longer sign in, and anyone signed in with one is signed out. The computer list is removed. Devices with the agent are not affected.</p>
    <Form key="disconnect" label="Disconnect domain" cancel={() => setStep("server")} submit={async () => { await api("/directory/settings", "DELETE"); done(); }}>{null}</Form></Dialog>;

  if (step === "server") return <Dialog title={connected ? "Domain settings" : "Connect a domain"} close={close}>
    <Form key="server" label="Continue" cancel={close} submit={async f => {
      const address = text(f, "server");
      const found = await api<DirectoryCertificate>("/directory/certificate", "POST", { server: address });
      setServer(address); setCertificate(found); setStep(found.trusted ? "account" : "certificate");
    }}><Field label="Domain controller" hint="Its full name, or its IP address if the Outrider server cannot look up domain names">
      <input name="server" required autoFocus defaultValue={server} placeholder="dc01.example.local" autoComplete="off" /></Field>
      {connected && <button type="button" className="quiet" onClick={() => setStep("disconnect")}>Disconnect this domain</button>}</Form></Dialog>;

  if (step === "certificate" && certificate) return <Dialog title="Is this your domain controller?" close={close}>
    <p>{server} presented this certificate. Outrider sends the account's password only to a server you trust.</p>
    <dl><div><dt>Name</dt><dd>{certificate.name}</dd></div><div><dt>Issued by</dt><dd>{certificate.issuer}</dd></div><div><dt>Expires</dt><dd>{when(certificate.expiresAt)}</dd></div>
      <div><dt>Thumbprint</dt><dd><code>{certificate.sha1}</code></dd></div></dl>
    <p className="muted">To be certain, compare the thumbprint on the domain controller: run <code>certlm.msc</code>, open Personal, then Certificates, and look at the certificate's details.</p>
    <div className="form-actions"><button onClick={() => setStep("server")}>Back</button><button className="primary" onClick={() => setStep("account")}>Trust this certificate</button></div></Dialog>;

  return <Dialog title="Account and groups" close={close}>
    <Form key="account" label={connected ? "Save settings" : "Connect domain"} cancel={() => setStep("server")} submit={async f => {
      const result = await api<{ warning?: string; error?: string }>("/directory/settings", "PUT", {
        server, certificateThumbprint: certificate!.thumbprint, account: text(f, "account"), password: String(f.get("password")) || null,
        adminGroup: text(f, "adminGroup"), operatorGroup: text(f, "operatorGroup"), viewerGroup: text(f, "viewerGroup"), syncMinutes: Number(f.get("syncMinutes")),
      });
      done([result.warning, result.error].filter(Boolean).join(" ") || undefined);
    }}>
      <Field label="Account" hint="An ordinary domain user with no administrator rights"><input name="account" required defaultValue={current?.account} autoFocus autoComplete="off" placeholder="svc-beacon" /></Field>
      <Field label="Password" hint={connected ? "Leave empty to keep the current one, unless the server or account changed" : "Stored encrypted on the Outrider server"}>
        <input name="password" type="password" required={!connected} autoComplete="new-password" /></Field>
      <fieldset><legend>Domain groups that can sign in to Outrider</legend>
        <Field label="Administrators"><input name="adminGroup" defaultValue={current ? current.adminGroup : "Beacon-Admins"} autoComplete="off" /></Field>
        <Field label="Operators"><input name="operatorGroup" defaultValue={current ? current.operatorGroup : "Beacon-Operators"} autoComplete="off" /></Field>
        <Field label="Viewers" hint="Leave a group empty if you do not need it"><input name="viewerGroup" defaultValue={current ? current.viewerGroup : "Beacon-Viewers"} autoComplete="off" /></Field></fieldset>
      <Field label="Sync computers every (minutes)"><input name="syncMinutes" type="number" min={5} max={1440} required defaultValue={current?.syncMinutes ?? 60} /></Field>
      {current && !current.renewsAutomatically && <p className="muted">Outrider could not find the authority that issued this certificate in the domain. When the certificate is renewed, trust the new one here.</p>}
    </Form></Dialog>;
}
