"use strict";
// The secret arrives after "#" and moves out of the address, so it is not in the history or in a copied link.
if (location.hash.length > 1) { sessionStorage.setItem("portal", location.hash.slice(1)); history.replaceState(null, "", "/"); }
const secret = sessionStorage.getItem("portal") ?? "";
const $ = id => document.getElementById(id);
const search = $("search").querySelector("input"), dialog = $("ask"), reason = dialog.querySelector("textarea");
const sending = new Set();
let apps = [], timer = 0, asking, round = 0;

const node = (tag, className, text) => { const e = document.createElement(tag); if (className) e.className = className; if (text !== undefined) e.textContent = text; return e; };
const show = (e, text) => { e.hidden = !text; if (e.textContent !== (text ?? "")) e.textContent = text ?? ""; };
const size = n => n < 1024 ** 2 ? "" : n < 1024 ** 3 ? `${Math.round(n / 1024 ** 2)} MB` : `${(n / 1024 ** 3).toFixed(1)} GB`;

async function load(app, reason) {
  clearTimeout(timer);
  const mine = ++round;
  let next = 10;
  try {
    const response = await fetch("/apps", { method: "POST", headers: { "X-Portal": secret, "Content-Type": "application/json" }, body: JSON.stringify({ app, reason }) });
    if (response.status === 403) return end("Open this page from the Start menu: Company Apps.");
    if (!response.ok) throw new Error();
    const view = await response.json();
    if (app) sending.delete(app);
    if (mine !== round) return; // A newer answer is on its way.
    show($("error"), view.error);
    if (!view.error || view.apps.length) {
      apps = view.apps;
      $("device").textContent = `For ${view.device}`;
      show($("notice"), view.restartPending ? "This PC needs a restart to finish installing. Save your work and restart when it suits you."
        : view.incomplete ? "Some apps may be missing from this list, because your groups cannot be checked right now." : "");
      show($("empty"), apps.length ? "" : "No apps are offered on this PC yet. Ask your IT team if you miss one.");
    }
    if (apps.some(a => a.state === "Installing")) next = 3;
    draw();
  } catch {
    if (app) sending.delete(app);
    if (mine !== round) return;
    return end("This page has been open for a long time and has lost its connection. Open Company Apps from the Start menu again.");
  }
  timer = setTimeout(load, next * 1000);
}

function end(text) { show($("error"), text); apps = []; draw(); $("search").hidden = true; $("empty").hidden = true; }

function send(app, reason) { sending.add(app.id); draw(); void load(app.id, reason); }

function action(app) {
  const box = node("div", "action");
  const button = (label, primary) => {
    const b = node("button", primary ? "primary" : "", label);
    b.setAttribute("aria-label", `${label} ${app.name}`);
    b.dataset.app = app.id;
    b.onclick = () => {
      if (!app.needsApproval) return send(app);
      asking = app;
      $("ask-title").textContent = `Request ${app.name}`;
      reason.value = "";
      dialog.returnValue = "";
      dialog.showModal();
    };
    box.append(b);
  };
  const state = (text, kind) => box.append(node("div", `state ${kind ?? ""}`, text));
  const note = text => { if (text) box.append(node("div", "meta", text)); };
  if (sending.has(app.id)) state("One moment…");
  else if (app.state === "Installing") { state(app.note || "Starting"); box.append(node("div", "progress")); }
  else if (app.state === "Installed") state("Installed", "good");
  else if (app.state === "Waiting") { state("Waiting for approval"); note("You can close this page."); }
  else if (app.state === "Declined") { state("Not approved"); note(app.note); button("Ask again"); }
  else if (app.state === "Failed") { state("It did not install", "bad"); note("Try again, or contact your IT team."); button(app.needsApproval ? "Request again" : "Try again"); }
  else button(app.needsApproval ? "Request" : "Install", true);
  return box;
}

function draw() {
  $("search").hidden = apps.length < 8;
  const text = search.value.trim().toLowerCase();
  const focused = document.activeElement?.dataset?.app;
  $("apps").replaceChildren(...apps.filter(a => `${a.name} ${a.description}`.toLowerCase().includes(text)).map(app => {
    const row = node("li"), about = node("div");
    about.append(node("h2", "", app.name));
    if (app.description) about.append(node("p", "", app.description));
    const facts = [app.version && `Version ${app.version}`, size(app.sizeBytes), app.needsApproval && app.state === "Available" && "Needs approval"].filter(Boolean);
    if (facts.length) about.append(node("p", "meta", facts.join(" · ")));
    row.append(about, action(app));
    return row;
  }));
  // Redrawing must not take the keyboard away from the button someone is on.
  if (focused) $("apps").querySelector(`[data-app="${focused}"]`)?.focus();
}

search.oninput = draw;
dialog.onclose = () => { if (dialog.returnValue === "send" && asking) send(asking, reason.value.trim() || undefined); asking = undefined; };
void load();
