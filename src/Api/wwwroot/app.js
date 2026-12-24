// The page asks the Api once a second and changes only what is different, so a click or the focus
// is never lost. Text from the server goes in as text, never as HTML.
const refreshMs = 1000;
const pageSize = 25;
const names = { InProgress: "In progress", CompletedWithErrors: "Completed with errors", LayoutChanged: "Page changed",
  OrderNotFound: "Order not found", SessionError: "Login failed", Transient: "Portal error", Unexpected: "Unexpected error" };
const normal = { failFirstSaves: 0, failureRate: 0, failureMode: "BeforeSave", delayMs: 0, layoutVersion: 1 };
const scenarios = [
  ["Normal", {}, "Every save works."],
  ["Slow", { delayMs: 500 }, "Every page takes half a second longer."],
  ["Errors that go away", { failFirstSaves: 2 }, "The first two saves of every order fail. The worker tries again and the run still completes."],
  ["Errors that stay", { failFirstSaves: 3 }, "Three saves of every order fail, so the worker gives up. Look at a failed job, then go back to Normal and retry it."],
  ["Lost answers", { failFirstSaves: 1, failureMode: "AfterSave" }, "The first save works, but the portal answers with an error. The worker looks at the order first and does not save twice."],
  ["Changed form", { layoutVersion: 2 }, "A field and a button have new names. After three failures the portal is paused. Go back to Normal and resume."],
].map(([name, changes, text]) => ({ name, text, settings: { ...normal, ...changes } }));

const $ = id => document.getElementById(id);
const state = { page: 1, runId: null, jobId: null };
let latest = 0; // answers of older requests are ignored
let timer;

const label = name => names[name] ?? name;
const time = value => new Date(value).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" });
const dateTime = value => new Date(value).toLocaleString();
const shortTime = value => new Date(value).toDateString() === new Date().toDateString() ? time(value) : dateTime(value);

function setText(element, text) {
  if (element.textContent !== String(text)) element.textContent = text;
}

function setAttribute(element, name, value) {
  if (element.getAttribute(name) !== String(value)) element.setAttribute(name, value);
}

function create(tag, className, ...children) {
  const element = document.createElement(tag);
  if (className) element.className = className;
  element.append(...children);
  return element;
}

/** Keeps the element of every item that is still there, in the order of the items. */
function reconcile(parent, items, make, update) {
  const old = new Map([...parent.children].map(child => [child.dataset.id, child]));
  items.forEach((item, index) => {
    let element = old.get(item.id);
    old.delete(item.id);
    if (!element) {
      element = make(item);
      element.dataset.id = item.id;
    }
    update(element, item);
    if (parent.children[index] !== element) parent.insertBefore(element, parent.children[index] ?? null);
  });
  old.forEach(element => element.remove());
}

async function request(url, options) {
  let response;
  try {
    response = await fetch(url, options);
  } catch {
    throw new Error("The Api does not answer. Trying again.");
  }
  const body = await response.json().catch(() => null);
  if (!response.ok) {
    const error = new Error(Object.values(body?.errors ?? {}).flat()[0] ?? body?.detail ?? `The Api answered with an error (${response.status}).`);
    error.status = response.status;
    throw error;
  }
  return body;
}

const post = (url, body) => request(url, {
  method: "POST",
  headers: { "Content-Type": "application/json" },
  body: body && JSON.stringify(body),
});

function showMessage(text) {
  $("message").hidden = !text;
  setText($("message"), text ?? "");
}

/** Runs one action of the user. Its error stays on the page until the next action. */
let actionError = null;
async function act(button, action) {
  button.disabled = true;
  actionError = null;
  try {
    await action();
  } catch (error) {
    actionError = error.message;
  }
  button.disabled = false;
  await refresh();
}

function drawPortal(portal) {
  const seconds = portal.pausedUntil && Math.max(0, Math.round((new Date(portal.pausedUntil) - Date.now()) / 1000));
  const left = seconds === null ? "until you resume" : `for ${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;
  setText($("portal"), portal.isPaused ? `Portal paused ${left}` : "Portal running");
  $("portal").classList.toggle("paused", portal.isPaused);
  $("pause").hidden = portal.isPaused;
  $("resume").hidden = !portal.isPaused;
}

function drawRuns(runs) {
  setAttribute($("all-runs"), "aria-pressed", state.runId === null);
  reconcile($("runs"), runs, run => {
    const button = create("button", "run",
      create("span", "top", create("span"), create("span")), create("span", "bar"), create("span", "hint"));
    button.type = "button";
    button.onclick = () => { state.runId = run.id; state.page = 1; refresh(); };
    return button;
  }, (button, run) => {
    const total = Object.values(run.counts).reduce((sum, count) => sum + count, 0);
    const [top, bar, hint] = button.children;
    setAttribute(button, "aria-pressed", state.runId === run.id);
    setText(top.children[0], shortTime(run.createdAt));
    setText(top.children[1], label(run.status));
    const parts = ["Succeeded", "Skipped", "Failed", "InProgress"].filter(status => run.counts[status]);
    reconcile(bar, parts.map(id => ({ id })), () => create("i"), (part, { id }) => {
      part.style.background = `var(--${id})`;
      part.style.width = `${run.counts[id] / total * 100}%`;
    });
    setText(hint, ["Succeeded", "Skipped", "Failed", "InProgress", "Pending"]
      .filter(status => run.counts[status]).map(status => `${run.counts[status]} ${label(status).toLowerCase()}`).join(", "));
  });
}

function drawJobs(result) {
  reconcile($("jobs"), result.items, job => {
    const open = create("button");
    open.type = "button";
    const row = create("tr", "", create("td", "", open), create("td"), create("td", "", create("span")),
      create("td", "number"), create("td"), create("td"));
    row.onclick = () => openJob(job.id);
    return row;
  }, (row, job) => {
    const [order, target, status, attempts, outcome, updated] = row.children;
    setText(order.firstChild, job.orderNumber);
    setText(target, job.targetStatus);
    setAttribute(status.firstChild, "class", `status ${job.status}`);
    setText(status.firstChild, label(job.status));
    setText(attempts, job.attempts);
    setText(outcome, job.errorType ? label(job.errorType) : job.confirmationId ?? "");
    setText(updated, shortTime(job.updatedAt));
  });

  const pages = Math.max(1, Math.ceil(result.total / pageSize));
  const filtered = $("search").value.trim() || $("status").value || state.runId;
  $("empty").hidden = result.total > 0;
  setText($("empty"), filtered ? "No job matches. Change the search or the filters." : "No jobs yet. Start a run to see them here.");
  setText($("total"), result.total === 1 ? "1 job" : `${result.total} jobs`);
  setText($("page"), `Page ${result.page} of ${pages}`);
  $("previous").disabled = result.page <= 1;
  $("next").disabled = result.page >= pages;
  if (result.page > pages) { state.page = pages; refresh(); }
}

function drawDetails(job) {
  setText($("details-title"), job.orderNumber);
  $("details-error").hidden = !job.lastError;
  setText($("details-error"), job.lastError ?? "");
  const fields = [
    ["Status", label(job.status)], ["Change to", job.targetStatus], ["Attempts", job.attempts],
    ["Error", job.errorType && label(job.errorType)], ["Confirmation", job.confirmationId],
    ["Last save clicked", job.saveAttemptedAt && dateTime(job.saveAttemptedAt)], ["Updated", dateTime(job.updatedAt)],
    ["Trace file", job.tracePath], ["Job id", job.id], ["Run id", job.runId],
  ].filter(([, value]) => value !== null && value !== undefined);
  reconcile($("fields"), fields.flatMap(([name, value]) => [{ id: `${name}-name`, tag: "dt", text: name }, { id: name, tag: "dd", text: value }]),
    item => create(item.tag), (element, item) => setText(element, item.text));

  $("retry").hidden = job.status !== "Failed";
  $("trace").hidden = $("viewer").hidden = !job.hasTrace;
  $("timeline").hidden = !job.timelineUrl;
  if (job.timelineUrl) setAttribute($("timeline"), "href", job.timelineUrl);
  setAttribute($("trace"), "href", `jobs/${job.id}/trace`);
  $("screenshot").hidden = !job.hasScreenshot;
  const image = $("screenshot").querySelector("img");
  if (job.hasScreenshot) setAttribute(image, "src", `jobs/${job.id}/screenshot?of=${encodeURIComponent(job.updatedAt)}`);
  else image.removeAttribute("src");
}

function drawScenarios(settings) {
  $("demo").hidden = !settings;
  if (!settings) return;
  const active = scenarios.find(scenario => Object.entries(scenario.settings).every(([key, value]) => settings[key] === value));
  for (const button of $("scenarios").children) setAttribute(button, "aria-pressed", button.textContent === active?.name);
  setText($("scenario-text"), active?.text ?? "Settings of your own.");
}

async function openJob(id) {
  state.jobId = id;
  try {
    const job = await request(`jobs/${id}`);
    if (state.jobId !== id) return; // another job was opened in the meantime
    drawDetails(job);
    if (!$("details").open) $("details").showModal();
  } catch (error) {
    showMessage(error.message);
  }
}

/** On its own and one at a time: a portal that hangs must not hold up the rest of the page. */
let askingPortal = false;
async function refreshScenarios() {
  if (askingPortal) return;
  askingPortal = true;
  try {
    drawScenarios((await request("demo/chaos")).settings);
  } catch (error) {
    if (error.status === 404) drawScenarios(null); // only this demo has it
  }
  askingPortal = false;
}

async function refresh() {
  clearTimeout(timer);
  refreshScenarios();
  const mine = ++latest;
  const query = new URLSearchParams({ page: state.page, pageSize });
  if ($("search").value.trim()) query.set("search", $("search").value.trim());
  if ($("status").value) query.set("status", $("status").value);
  if (state.runId) query.set("runId", state.runId);
  try {
    const [portal, runs, jobs, details] = await Promise.all([
      request("portal"), request("runs"), request(`jobs?${query}`),
      $("details").open ? request(`jobs/${state.jobId}`) : null,
    ]);
    if (mine !== latest) return;
    drawPortal(portal);
    drawRuns(runs);
    drawJobs(jobs);
    if (details && details.id === state.jobId) drawDetails(details);
    showMessage(actionError);
  } catch (error) {
    if (mine !== latest) return;
    showMessage(error.message);
  }
  if (mine === latest) timer = setTimeout(refresh, refreshMs);
}

$("scenarios").append(...scenarios.map(({ name, settings }) => {
  const button = create("button", "", name);
  button.type = "button";
  button.onclick = () => act(button, () => post("demo/chaos", settings));
  return button;
}));
$("start").onsubmit = event => {
  event.preventDefault();
  act(event.submitter ?? $("start").querySelector("button"), async () => {
    const run = await post("runs", { count: $("count").valueAsNumber });
    state.runId = run.id;
    state.page = 1;
    $("search").value = $("status").value = "";
  });
};
$("pause").onclick = event => act(event.currentTarget, () => post("portal/pause"));
$("resume").onclick = event => act(event.currentTarget, () => post("portal/resume"));
$("retry").onclick = event => act(event.currentTarget, () => post(`jobs/${state.jobId}/retry`));
$("close").onclick = () => $("details").close();
$("all-runs").onclick = () => { state.runId = null; state.page = 1; refresh(); };
$("previous").onclick = () => { state.page = Math.max(1, state.page - 1); refresh(); }; // two clicks can come before an answer
$("next").onclick = () => { state.page++; refresh(); };
$("status").onchange = () => { state.page = 1; refresh(); };
let typing;
$("search").oninput = () => {
  clearTimeout(typing);
  typing = setTimeout(() => { state.page = 1; refresh(); }, 200);
};
refresh();
