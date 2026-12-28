import { StrictMode, useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter, NavLink, Route, Routes, useLocation } from "react-router";
import { api, ApiError, type Me } from "./api";
import { Account, Login, MfaRequired, Setup } from "./Auth";
import { Dashboard } from "./Dashboard";
import { DeviceDetailPage, Devices } from "./Devices";
import { DirectoryPage } from "./Directory";
import { Approvals, JobPage, Jobs, NewJob, Scripts } from "./Jobs";
import { Deploy, SoftwarePage } from "./Software";
import { PatchingPage } from "./Patching";
import { Alerts, Reports } from "./Monitoring";
import { Groups } from "./Targets";
import { Audit, Enrollment, SettingsPage, Users } from "./Admin";
import { ErrorNote, Limited, PageHead } from "./ui";
import "@fontsource/barlow-semi-condensed/latin-500.css";
import "@fontsource/barlow-semi-condensed/latin-600.css";
import "./styles.css";

type Session = { kind: "loading" } | { kind: "setup" } | { kind: "login" } | { kind: "error"; message: string } | { kind: "in"; me: Me };

function App() {
  const [session, setSession] = useState<Session>({ kind: "loading" });
  async function refresh() {
    try {
      if ((await api<{ required: boolean }>("/setup")).required) return setSession({ kind: "setup" });
      setSession({ kind: "in", me: await api<Me>("/auth/me") });
    } catch (e) {
      setSession(e instanceof ApiError && e.status === 401 ? { kind: "login" } : { kind: "error", message: (e as Error).message });
    }
  }
  useEffect(() => {
    void refresh();
    const out = () => setSession({ kind: "login" });
    window.addEventListener("signed-out", out);
    return () => window.removeEventListener("signed-out", out);
  }, []);

  switch (session.kind) {
    case "loading": return null;
    case "setup": return <Setup done={refresh} />;
    case "login": return <Login done={refresh} />;
    case "error": return <main className="auth"><ErrorNote message={session.message} /><button onClick={refresh}>Try again</button></main>;
    case "in": {
      const signOut = () => api("/auth/logout", "POST").finally(refresh);
      return session.me.mfaRequired && !session.me.mfa ? <MfaRequired done={refresh} signOut={signOut} /> : <Shell me={session.me} refresh={refresh} signOut={signOut} />;
    }
  }
}

function Shell({ me, refresh, signOut }: { me: Me; refresh: () => void; signOut: () => void }) {
  const admin = me.role === "Administrator", operator = me.role !== "Viewer";
  const { pathname } = useLocation();
  useEffect(() => { void window.scrollTo(0, 0); }, [pathname]);
  const limited = !!me.limitedTo;
  return <Limited value={limited}><div className="shell">
    <nav className="side" aria-label="Main">
      <div className="brand"><img src="/icon.svg" alt="" width="26" height="26" />Outrider</div>
      <NavLink to="/" end>Dashboard</NavLink>
      <NavLink to="/devices">Devices</NavLink>
      <NavLink to="/questions">Questions</NavLink>
      <NavLink to="/actions">Actions</NavLink>
      <NavLink to="/software">Software</NavLink>
      <NavLink to="/patching">Patching</NavLink>
      {!limited && <NavLink to="/alerts">Alerts</NavLink>}
      <NavLink to="/reports">Reports</NavLink>
      <NavLink to="/groups">Groups</NavLink>
      {operator && <NavLink to="/scripts">Scripts</NavLink>}
      {!limited && <NavLink to="/directory">Active Directory</NavLink>}
      {admin && <><NavLink to="/enrollment">Enrollment</NavLink><NavLink to="/users">Users</NavLink><NavLink to="/audit">Audit log</NavLink><NavLink to="/settings">Settings</NavLink></>}
      <div className="account"><NavLink to="/account"><strong>{me.username}</strong><small>{me.role}{me.limitedTo && `, only ${me.limitedTo.join(", ")}`}</small></NavLink>
        <button className="quiet" onClick={signOut}>Sign out</button></div>
    </nav>
    <main>
      <Routes>
        <Route path="/" element={<Dashboard admin={admin} />} />
        <Route path="/devices" element={<Devices role={me.role} />} />
        <Route path="/devices/:id" element={<DeviceDetailPage role={me.role} />} />
        {([["/questions", "Question"], ["/actions", "Action"]] as const).map(([path, kind]) => <Route key={path} path={path}>
          <Route index element={<Jobs key={kind} kind={kind} role={me.role} />} />
          {operator && <Route path="new" element={<NewJob key={kind} kind={kind} role={me.role} />} />}
          <Route path=":id" element={<JobPage key={pathname} kind={kind} role={me.role} />} /></Route>)}
        <Route path="/software" element={<SoftwarePage role={me.role} />} />
        {operator && <Route path="/software/:id/deploy" element={<Deploy key={pathname} />} />}
        <Route path="/deployments/:id" element={<JobPage key={pathname} kind="Deployment" role={me.role} />} />
        <Route path="/patching" element={<PatchingPage role={me.role} />} />
        <Route path="/patch-runs/:id" element={<JobPage key={pathname} kind="Patching" role={me.role} />} />
        <Route path="/approvals" element={<Approvals />} />
        {!limited && <Route path="/alerts" element={<Alerts admin={admin} />} />}
        <Route path="/reports" element={<Reports />} />
        <Route path="/groups" element={<Groups role={me.role} />} />
        {operator && <Route path="/scripts" element={<Scripts admin={admin} />} />}
        <Route path="/directory" element={<DirectoryPage admin={admin} />} />
        <Route path="/account" element={<Account me={me} refresh={refresh} />} />
        {admin && <><Route path="/enrollment" element={<Enrollment />} />
          <Route path="/users" element={<Users me={me} />} /><Route path="/audit" element={<Audit />} /><Route path="/settings" element={<SettingsPage />} /></>}
        <Route path="*" element={<PageHead title="Page not found" note="Choose a page from the menu." />} />
      </Routes>
    </main>
  </div></Limited>;
}

createRoot(document.getElementById("root")!).render(<StrictMode><BrowserRouter><App /></BrowserRouter></StrictMode>);
