const $ = (id) => document.getElementById(id);
let state = null;
let revealedToken = null;
let loading = false;

const escapeHtml = (value) =>
  String(value ?? "").replace(/[&<>"']/g, (ch) => ({
    "&": "&amp;",
    "<": "&lt;",
    ">": "&gt;",
    '"': "&quot;",
    "'": "&#39;",
  }[ch]));

const formatBytes = (bytes) => {
  if (!Number.isFinite(bytes) || bytes < 0) return "—";
  if (bytes < 1024) return `${bytes} B`;
  const units = ["KB", "MB", "GB", "TB"];
  let value = bytes / 1024;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${value.toFixed(value >= 10 ? 0 : 1)} ${units[unit]}`;
};

const formatDate = (value) => {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "—";
  return date.toLocaleString(undefined, {
    month: "short",
    day: "numeric",
    hour: "2-digit",
    minute: "2-digit",
  });
};

const setText = (id, value) => {
  const element = $(id);
  if (element) element.textContent = value;
};

const copyText = async (value) => {
  if (!value) return;
  try {
    await navigator.clipboard.writeText(value);
  } catch {
    const field = document.createElement("textarea");
    field.value = value;
    field.style.position = "fixed";
    field.style.opacity = "0";
    document.body.appendChild(field);
    field.select();
    document.execCommand("copy");
    field.remove();
  }
  setText("top-status", "Copied");
  window.setTimeout(() => {
    if (state) setText("top-status", state.server.running ? "Server running" : "Server stopped");
  }, 1600);
};

const renderList = (listId, emptyId, html) => {
  const list = $(listId);
  const empty = $(emptyId);
  list.innerHTML = html;
  empty.hidden = html.length > 0;
};

const renderPeers = (peers) => {
  renderList(
    "peers-list",
    "peers-empty",
    peers.map((peer) => `
      <div class="item">
        <span class="kind">${escapeHtml(peer.kind)}</span>
        <div class="item-main">
          <strong>${escapeHtml(peer.name)}</strong>
          <span>${escapeHtml(peer.remoteAddress)}</span>
        </div>
        <div class="item-side">${escapeHtml(formatDate(peer.connectedAt))}</div>
      </div>`).join("")
  );
};

const renderFiles = (files) => {
  renderList(
    "files-list",
    "files-empty",
    files.map((file) => `
      <div class="item">
        <div class="item-main">
          <strong>${escapeHtml(file.name)}</strong>
          <span>${escapeHtml(file.direction)} · ${escapeHtml(formatDate(file.createdAt))}</span>
        </div>
        <div class="item-side">${escapeHtml(formatBytes(file.size))}</div>
      </div>`).join("")
  );
};

const renderAiRuns = (runs) => {
  const recent = runs.slice(-100).reverse();
  renderList(
    "ai-list",
    "ai-empty",
    recent.map((run) => `
      <div class="item">
        <span class="kind">${escapeHtml(run.kind)}</span>
        <div class="item-main">
          <strong>${escapeHtml(run.provider)} · ${escapeHtml(run.status)}</strong>
          <span>${escapeHtml(run.summary)}</span>
        </div>
        <div class="item-side">${escapeHtml(formatDate(run.at))}</div>
      </div>`).join("")
  );
  setText("ai-count", `${runs.length} AI runs`);
};

const renderProcessActions = (actions) => {
  const recent = actions.slice(-100).reverse();
  renderList(
    "action-list",
    "action-empty",
    recent.map((action) => `
      <div class="item">
        <span class="kind">${escapeHtml(action.action)}</span>
        <div class="item-main">
          <strong>${escapeHtml(action.process)} · ${escapeHtml(action.status)}</strong>
          <span>${escapeHtml(action.effect)}</span>
        </div>
        <div class="item-side">${escapeHtml(formatDate(action.at))}</div>
      </div>`).join("")
  );
};

const renderActivity = (activity) => {
  const recent = activity.slice(-100).reverse();
  renderList(
    "activity-list",
    "activity-empty",
    recent.map((event) => `
      <div class="item">
        <span class="kind ${escapeHtml(event.kind)}">${escapeHtml(event.kind)}</span>
        <div class="item-main">
          <strong>${escapeHtml(event.summary)}</strong>
        </div>
        <div class="item-side">${escapeHtml(formatDate(event.at))}</div>
      </div>`).join("")
  );
  setText("activity-count", `${activity.length} events`);
};

const render = () => {
  if (!state) return;
  const server = state.server;
  const urls = state.urls;
  const authenticated = state.authenticated;

  const status = server.running ? "running" : "stopped";
  const pill = $("status-pill");
  pill.textContent = server.running ? "Running" : "Stopped";
  pill.className = `status ${status}`;
  $("hero-dot").className = `dot ${status}`;
  setText("hero-state", server.running ? "Server running" : "Server stopped");
  setText("top-status", server.running ? "Server running" : "Server stopped");
  setText("server-version", server.version || "0.1.0");
  setText("file-url", urls.fileServer || "Not running");
  setText("dashboard-local", urls.dashboardLocal || "—");
  setText("dashboard-tailscale", urls.dashboardTailscale || "Tailscale not found");
  setText("activity-cap", "200");
  setText("footer-now", new Date().toLocaleString());

  $("copy-file").disabled = !urls.fileServer;
  $("login-card").hidden = authenticated;

  $("token-unlocked").hidden = !authenticated;
  $("token-locked").hidden = authenticated;
  setText("token-state", authenticated ? "session" : "hidden");
  if (authenticated) {
    setText("token-value", revealedToken || state.tokenMasked || "••••••••••••••••••••••••••");
  } else {
    revealedToken = null;
  }

  $("peers-locked").hidden = authenticated;
  $("files-locked").hidden = authenticated;
  $("activity-locked").hidden = authenticated;
  $("ai-locked").hidden = authenticated;
  $("ai-content").hidden = !authenticated;
  $("peers-list").hidden = !authenticated;
  $("files-list").hidden = !authenticated;
  $("activity-list").hidden = !authenticated;
  $("peers-empty").hidden = true;
  $("files-empty").hidden = true;
  $("activity-empty").hidden = true;
  $("ai-empty").hidden = true;
  $("action-empty").hidden = true;

  if (!authenticated) {
    setText("peer-count", "locked");
    setText("file-count", "locked");
    setText("activity-count", "locked");
    setText("ai-count", "locked");
    setText("mcp-state", "hidden");
    $("peers-list").innerHTML = "";
    $("files-list").innerHTML = "";
    $("activity-list").innerHTML = "";
    $("ai-list").innerHTML = "";
    $("action-list").innerHTML = "";
    return;
  }

  setText("peer-count", `${state.peerCount} connected`);
  setText("file-count", `${state.fileCount} · ${formatBytes(state.fileBytes)}`);
  renderPeers(state.peers || []);
  renderFiles(state.files || []);
  renderAiRuns(state.aiRuns || []);
  renderProcessActions(state.processActions || []);
  setText("mcp-state", state.mcpEnabled
    ? (state.mcpCommandEnabled ? "on, with run_command enabled" : "on, run_command off")
    : "off");
  renderActivity(state.activity || []);
};

const load = async () => {
  if (loading) return;
  loading = true;
  try {
    const response = await fetch("/api/state", { cache: "no-store" });
    if (!response.ok) throw new Error(`HTTP ${response.status}`);
    state = await response.json();
    render();
  } catch {
    setText("top-status", "Dashboard offline");
  } finally {
    loading = false;
  }
};

$("refresh").addEventListener("click", load);

$("copy-file").addEventListener("click", () => copyText(state?.urls?.fileServer));

$("reveal-token").addEventListener("click", async () => {
  if (revealedToken) {
    revealedToken = null;
    setText("token-value", state?.tokenMasked || "••••••••••••••••••••••••••");
    $("reveal-token").textContent = "Reveal";
    return;
  }

  try {
    const response = await fetch("/api/token", { cache: "no-store" });
    if (!response.ok) throw new Error("locked");
    const payload = await response.json();
    revealedToken = payload.token;
    setText("token-value", revealedToken);
    $("reveal-token").textContent = "Hide";
  } catch {
    setText("top-status", "Token unavailable");
  }
});

$("copy-token").addEventListener("click", async () => {
  if (revealedToken) {
    await copyText(revealedToken);
    return;
  }
  try {
    const response = await fetch("/api/token", { cache: "no-store" });
    if (!response.ok) throw new Error("locked");
    const payload = await response.json();
    await copyText(payload.token);
  } catch {
    setText("top-status", "Token unavailable");
  }
});

$("login-form").addEventListener("submit", (event) => event.preventDefault());

$("login-submit").addEventListener("click", async () => {
  const field = $("login-token");
  const token = (field.value || "").trim();
  if (!token) {
    setText("login-error", "Paste the token from the desktop app.");
    return;
  }

  setText("login-error", "");
  $("login-submit").disabled = true;
  try {
    const response = await fetch("/api/login", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ token }),
    });
    if (!response.ok) {
      setText("login-error", "That token was not accepted.");
      return;
    }
    field.value = "";
    await load();
  } catch {
    setText("login-error", "The dashboard did not answer.");
  } finally {
    $("login-submit").disabled = false;
  }
});

$("login-token").addEventListener("keydown", (event) => {
  if (event.key === "Enter") {
    event.preventDefault();
    $("login-submit").click();
  }
});

load();
window.setInterval(load, 3000);
