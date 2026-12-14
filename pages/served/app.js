const REPO = "rigatoni534/rigatools";
const API = `https://api.github.com/repos/${REPO}`;

function applyTheme() {
  const saved = localStorage.getItem("rigatools-theme");
  const root = document.documentElement;
  root.classList.remove("mdui-theme-auto", "mdui-theme-light", "mdui-theme-dark");
  root.classList.add(saved === "dark" ? "mdui-theme-dark" : saved === "light" ? "mdui-theme-light" : "mdui-theme-auto");
  const icon = document.getElementById("theme-toggle-icon");
  if (icon) {
    icon.textContent = saved === "dark" ? "dark_mode" : saved === "light" ? "light_mode" : "brightness_auto";
  }
}

function setupTheme() {
  applyTheme();
  const btn = document.getElementById("theme-toggle");
  if (!btn) return;
  btn.addEventListener("click", () => {
    const now = localStorage.getItem("rigatools-theme") || "auto";
    const next = now === "auto" ? "light" : now === "light" ? "dark" : "auto";
    localStorage.setItem("rigatools-theme", next);
    applyTheme();
  });
}

function markActive() {
  const path = location.pathname.replace(/\/index\.html$/, "/").replace(/\/$/, "") || "/";
  document.querySelectorAll(".nav a").forEach((a) => {
    const href = a.getAttribute("href");
    const target = href === ".." || href === "../" ? "" : href.replace(/\.\/$/, "").replace(/^\.\./, "");
    if ((target === "" && path === "") || (target && path.endsWith(target.replace(/^\//, "")))) {
      a.classList.add("active");
    }
  });
}

async function fetchLatestRelease() {
  const res = await fetch(`${API}/releases?per_page=5`, { headers: { Accept: "application/vnd.github+json" } });
  if (!res.ok) throw new Error(`GitHub said ${res.status}`);
  return res.json();
}

function timeAgo(iso) {
  const days = Math.floor((Date.now() - new Date(iso).getTime()) / 86400000);
  if (days <= 0) return "today";
  if (days === 1) return "yesterday";
  if (days < 30) return `${days} days ago`;
  const months = Math.floor(days / 30);
  return months === 1 ? "a month ago" : `${months} months ago`;
}

async function setupHome() {
  const el = document.getElementById("latest-release");
  if (!el) return;
  try {
    const releases = await fetchLatestRelease();
    const latest = releases.find((r) => !r.draft) || releases[0];
    el.textContent = latest ? (latest.draft ? `draft ${latest.tag_name}` : latest.tag_name) : "no releases yet";
  } catch {
    el.textContent = "no releases yet";
  }
}

async function setupUpdates() {
  const list = document.getElementById("updates-list");
  if (!list) return;
  const render = (items) => {
    if (!items.length) {
      list.innerHTML = `<div class="row"><span class="msr">info</span><div><h3>No releases yet</h3><p>The first draft will show up here after the release workflow runs.</p></div></div>`;
      return;
    }
    list.innerHTML = items
      .map((r) => {
        const badge = r.draft ? `<span class="badge">draft</span>` : "";
        const body = (r.body || "No notes yet.").split("\n").slice(0, 2).join(" ").replace(/[#*_`]/g, "");
        return `<div class="row">
          <span class="msr">${r.draft ? "edit_note" : "new_releases"}</span>
          <div>
            <h3><a href="${r.html_url}" target="_blank" rel="noopener">${r.name || r.tag_name}</a> ${badge}</h3>
            <p>${body}</p>
          </div>
          <span class="when">${timeAgo(r.published_at || r.created_at)}</span>
        </div>`;
      })
      .join("");
  };

  try {
    render(await fetchLatestRelease());
  } catch {
    list.innerHTML = `<div class="row"><span class="msr">cloud_off</span><div><h3>Could not load releases</h3><p>Read them on <a href="https://github.com/${REPO}/releases" target="_blank" rel="noopener">GitHub</a>.</p></div></div>`;
  }
}

async function setupDownload() {
  const win = document.getElementById("dl-windows");
  const apk = document.getElementById("dl-android");
  if (!win && !apk) return;
  try {
    const releases = await fetchLatestRelease();
    const latest = releases.find((r) => !r.draft && r.assets && r.assets.length) || releases[0];
    const assets = (latest && latest.assets) || [];
    const winAsset = assets.find((a) => a.name.endsWith(".zip"));
    const apkAsset = assets.find((a) => a.name.endsWith(".apk"));
    if (win && winAsset) { win.href = winAsset.browser_download_url; win.removeAttribute("disabled"); }
    if (apk && apkAsset) { apk.href = apkAsset.browser_download_url; apk.removeAttribute("disabled"); }
    const note = document.getElementById("dl-note");
    if (note && latest) note.textContent = `Latest build: ${latest.tag_name}${latest.draft ? " (draft)" : ""}`;
  } catch {
    /* keep the fallback links */
  }
}

document.addEventListener("DOMContentLoaded", () => {
  setupTheme();
  markActive();
  setupHome();
  setupUpdates();
  setupDownload();
});
