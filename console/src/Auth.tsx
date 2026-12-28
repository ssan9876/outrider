import { useEffect, useMemo, useState, type ReactNode } from "react";
import { encode } from "uqr";
import { api, save, type Me } from "./api";
import { Dialog, ErrorNote, Field, Form, PageHead } from "./ui";

const Card = ({ title, note, children }: { title: string; note?: ReactNode; children: ReactNode }) =>
  <main className="auth"><img src="/icon.svg" alt="" width="40" height="40" /><h1>{title}</h1>{note && <p className="muted">{note}</p>}{children}</main>;

const text = (data: FormData, name: string) => String(data.get(name) ?? "");

export const Setup = ({ done }: { done: () => void }) =>
  <Card title="Set up Outrider" note={<>Create the first administrator. The setup token is in <code>setup-token.txt</code> in the server's data folder.</>}>
    <Form label="Create administrator" submit={async d => {
      await api("/setup", "POST", { token: text(d, "token"), username: text(d, "username"), password: text(d, "password") });
      done();
    }}>
      <Field label="Setup token"><input name="token" required autoFocus autoComplete="off" /></Field>
      <Field label="Username"><input name="username" required autoComplete="username" /></Field>
      <Field label="Password" hint="At least 12 characters"><input name="password" type="password" minLength={12} required autoComplete="new-password" /></Field>
    </Form>
  </Card>;

export function Login({ done }: { done: () => void }) {
  const [ticket, setTicket] = useState<string>();
  const [recovery, setRecovery] = useState(false);
  if (!ticket) return <Card key="password" title="Sign in to Outrider">
    <Form label="Sign in" submit={async d => {
      const next = await api<{ ticket: string } | undefined>("/auth/login", "POST", { username: text(d, "username"), password: text(d, "password") });
      if (next) setTicket(next.ticket); else done();
    }}>
      <Field label="Username"><input name="username" required autoFocus autoComplete="username" /></Field>
      <Field label="Password"><input name="password" type="password" required autoComplete="current-password" /></Field>
    </Form>
  </Card>;
  return <Card key="code" title={recovery ? "Use a recovery code" : "Enter your code"}
    note={recovery ? "Each recovery code works once." : "Open your authenticator app and enter the 6 digits for Outrider."}>
    <Form key={String(recovery)} label="Sign in" submit={async d => {
      await api("/auth/login/code", "POST", { ticket, code: text(d, "code"), remember: d.get("remember") === "on" });
      done();
    }}>
      {recovery ? <Field label="Recovery code"><input name="code" className="mono" required autoFocus autoComplete="off" spellCheck={false} /></Field> : <CodeField />}
      <label className="check"><input type="checkbox" name="remember" />Do not ask for a code in this browser for 30 days</label>
    </Form>
    <div className="auth-links"><button className="quiet" onClick={() => setRecovery(r => !r)}>{recovery ? "Use the app instead" : "I do not have my phone"}</button>
      <button className="quiet" onClick={() => { setTicket(undefined); setRecovery(false); }}>Start again</button></div>
  </Card>;
}

const CodeField = () => <Field label="6-digit code"><input name="code" className="code" required autoFocus inputMode="numeric" autoComplete="one-time-code" pattern="\s*\d{3}\s*\d{3}\s*" title="6 digits" maxLength={9} /></Field>;

interface MfaStart { ticket: string; secret: string; uri: string }

/** Pairs an authenticator app, then shows the recovery codes. The QR code is drawn here, so the secret goes nowhere else. */
function MfaSetup({ done, cancel }: { done: () => void; cancel?: () => void }) {
  const [start, setStart] = useState<MfaStart>();
  const [codes, setCodes] = useState<string[]>();
  const [error, setError] = useState<string>();
  useEffect(() => { let on = true; api<MfaStart>("/auth/mfa/start", "POST").then(s => on && setStart(s), (e: Error) => on && setError(e.message)); return () => { on = false; }; }, []);
  if (codes) return <RecoveryCodes codes={codes} done={done} />;
  if (!start) return <ErrorNote message={error} />;
  return <><ol className="steps">
    <li>Open an authenticator app on your phone, such as Microsoft Authenticator or Google Authenticator, and add an account.</li>
    <li>Scan this code.<QrCode text={start.uri} />
      <details><summary>Cannot scan it?</summary><p>Enter this key in the app instead: <code>{start.secret.match(/.{1,4}/g)!.join(" ")}</code></p></details></li>
    <li>Enter the 6 digits that the app shows.</li></ol>
    <Form label="Turn on" cancel={cancel} submit={async d => setCodes((await api<{ codes: string[] }>("/auth/mfa/confirm", "POST", { ticket: start.ticket, code: text(d, "code") })).codes)}><CodeField /></Form></>;
}

function QrCode({ text }: { text: string }) {
  const { size, data } = useMemo(() => encode(text, { border: 3 }), [text]);
  return <svg className="qr" viewBox={`0 0 ${size} ${size}`} role="img" aria-label="QR code for your authenticator app" shapeRendering="crispEdges"><rect width={size} height={size} fill="#fff" />
    <path fill="#000" d={data.flatMap((row, y) => row.map((on, x) => on ? `M${x} ${y}h1v1h-1z` : "")).join("")} /></svg>;
}

function RecoveryCodes({ codes, done }: { codes: string[]; done: () => void }) {
  return <><h2>Save your recovery codes</h2><p>If you lose your phone, each of these signs you in once. Keep them somewhere other than your phone. They are shown only now.</p>
    <ul className="recovery">{codes.map(c => <li key={c}>{c}</li>)}</ul>
    <div className="form-actions"><button onClick={() => save(new Blob(["Outrider recovery codes. Each works once.\r\n\r\n" + codes.join("\r\n") + "\r\n"], { type: "text/plain" }), "outrider-recovery-codes.txt")}>Download</button>
      <button className="primary" onClick={done}>I saved them</button></div></>;
}

/** Shown instead of the console while the role needs an authenticator app and there is none. */
export const MfaRequired = ({ done, signOut }: { done: () => void; signOut: () => void }) =>
  <Card title="Set up your authenticator app" note="Your role can change other PCs, so signing in takes a code from your phone as well as your password."><div className="mfa"><MfaSetup done={done} /></div>
    <div className="auth-links"><button className="quiet" onClick={signOut}>Sign out</button></div></Card>;

export function Account({ me, refresh }: { me: Me; refresh: () => void }) {
  const [saved, setSaved] = useState(0);
  const [open, setOpen] = useState<"setup" | "codes" | "remove">();
  const [codes, setCodes] = useState<string[]>();
  const close = () => { setOpen(undefined); setCodes(undefined); refresh(); };
  return <><PageHead title="Your account" note={`${me.username}, ${me.role}`} />
    <section className="panel narrow"><h2>Authenticator app</h2>
      {me.mfa ? <><p><span className="status"><i className="dot good" aria-hidden="true" />On</span>Signing in takes your password and a code from your phone.</p>
        <p className={me.recoveryCodes < 3 ? "notice" : "muted"}>{me.recoveryCodes} of 10 recovery codes left.</p>
        <div className="actions"><button onClick={() => setOpen("codes")}>New recovery codes</button><button onClick={() => setOpen("remove")}>{me.mfaRequired ? "Change phone" : "Turn off"}</button></div></>
        : <><p>Add a code from your phone to your sign-in, so that a stolen password is not enough.</p><button className="primary" onClick={() => setOpen("setup")}>Set up</button></>}</section>
    {!me.directory && <section className="panel narrow"><h2>Password</h2><p className="muted">Changing it signs you out on other browsers.</p><Form key={saved} label="Change password" submit={async d => {
      await api("/auth/password", "POST", { currentPassword: text(d, "current"), newPassword: text(d, "next") });
      setSaved(n => n + 1);
    }}>
      <Field label="Current password"><input name="current" type="password" required autoComplete="current-password" /></Field>
      <Field label="New password" hint="At least 12 characters"><input name="next" type="password" minLength={12} required autoComplete="new-password" /></Field>
    </Form>{saved > 0 && <p role="status">Password changed.</p>}</section>}
    {open === "setup" && <Dialog title="Set up your authenticator app" close={close}><MfaSetup done={close} cancel={close} /></Dialog>}
    {open === "codes" && <Dialog title="New recovery codes" close={close}>{codes ? <RecoveryCodes codes={codes} done={close} /> : <><p>Your old recovery codes stop working.</p>
      <Form label="Create new codes" cancel={close} submit={async d => setCodes((await api<{ codes: string[] }>("/auth/mfa/recovery-codes", "POST", { code: text(d, "code") })).codes)}><CodeField /></Form></>}</Dialog>}
    {open === "remove" && <Dialog title={me.mfaRequired ? "Change phone" : "Turn off the authenticator app?"} close={close}>
      <p>{me.mfaRequired ? "Enter a code from your current phone. Then you set up the new one." : "After this, your password alone signs you in."}</p>
      <Form label={me.mfaRequired ? "Continue" : "Turn off"} cancel={close} submit={async d => { await api("/auth/mfa/remove", "POST", { code: text(d, "code") }); close(); }}>
        <Field label="Code from your app, or a recovery code"><input name="code" required autoFocus autoComplete="one-time-code" /></Field></Form></Dialog>}
  </>;
}
