import { useState, type ReactNode } from "react";
import { api } from "./api";
import { Field, Form, PageHead } from "./ui";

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

export const Login = ({ done }: { done: () => void }) =>
  <Card title="Sign in to Outrider">
    <Form label="Sign in" submit={async d => {
      await api("/auth/login", "POST", { username: text(d, "username"), password: text(d, "password") });
      done();
    }}>
      <Field label="Username"><input name="username" required autoFocus autoComplete="username" /></Field>
      <Field label="Password"><input name="password" type="password" required autoComplete="current-password" /></Field>
    </Form>
  </Card>;

export function ChangePassword() {
  const [saved, setSaved] = useState(0);
  return <><PageHead title="Change password" note="This signs you out on other browsers." />
    <section className="panel narrow"><Form key={saved} label="Change password" submit={async d => {
      await api("/auth/password", "POST", { currentPassword: text(d, "current"), newPassword: text(d, "next") });
      setSaved(n => n + 1);
    }}>
      <Field label="Current password"><input name="current" type="password" required autoComplete="current-password" /></Field>
      <Field label="New password" hint="At least 12 characters"><input name="next" type="password" minLength={12} required autoComplete="new-password" /></Field>
    </Form>{saved > 0 && <p role="status">Password changed.</p>}</section></>;
}
