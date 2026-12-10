(() => {
  const pending = new Map();
  let nextId = 1;

  function rpc(action, payload = {}) {
    return new Promise((resolve) => {
      const id = String(nextId++);
      pending.set(id, resolve);
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage({ id, action, payload });
      } else {
        resolve({});
      }
    });
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener("message", (event) => {
      const msg = event.data;
      if (msg && msg.id && pending.has(msg.id)) {
        const resolve = pending.get(msg.id);
        pending.delete(msg.id);
        resolve(msg.result || {});
      }
    });
  }

  let currentConfig = {};

  function updateMatchBadge(res) {
    if (!res) return;
    const total = res.totalCount ?? 0;
    const filtered = res.filterCount ?? 0;
    const badge = document.getElementById("filterMatchBadge");
    if (badge) badge.textContent = `Matching: ${filtered.toLocaleString()} of ${total.toLocaleString()}`;
    const pill = document.getElementById("dbStatusBadge");
    if (pill) pill.textContent = `${filtered.toLocaleString()} / ${total.toLocaleString()} media ready`;
  }

  function renderFolderChips() {
    const container = document.getElementById("selectedFoldersList");
    const raw = currentConfig.folders || "";
    const folders = raw.split(/\r?\n|;/).map(s => s.trim()).filter(Boolean);
    container.innerHTML = "";
    if (folders.length === 0) {
      container.innerHTML = `<div class="muted">No folders selected. Click "+ Add Folder…" to begin.</div>`;
      return;
    }
    folders.forEach((folder) => {
      const chip = document.createElement("div");
      chip.className = "folder-chip";
      const span = document.createElement("span");
      span.textContent = folder;
      const btn = document.createElement("button");
      btn.type = "button";
      btn.textContent = "Remove";
      btn.onclick = async () => {
        const updated = folders.filter(f => f.toLowerCase() !== folder.toLowerCase()).join("\n");
        await setSetting("folders", updated);
        document.getElementById("folders").value = updated;
        renderFolderChips();
      };
      chip.append(span, btn);
      container.appendChild(chip);
    });
  }

  async function loadFolderTree() {
    const tree = document.getElementById("folderTree");
    tree.innerHTML = "";
    const drives = await rpc("getDrives");
    if (!Array.isArray(drives)) return;
    drives.forEach((d) => tree.appendChild(createTreeNode(d.path, d.title, d.ready)));
  }

  function createTreeNode(path, title, hasChildren) {
    const wrap = document.createElement("div");
    const row = document.createElement("div");
    row.className = "tree-node";

    const exp = document.createElement("button");
    exp.type = "button";
    exp.className = "tree-expander";
    exp.textContent = hasChildren ? "▸" : "•";

    const cb = document.createElement("input");
    cb.type = "checkbox";
    const selectedFolders = (currentConfig.folders || "").split(/\r?\n|;/).map(s => s.trim().toLowerCase());
    cb.checked = selectedFolders.includes(path.toLowerCase());
    cb.onchange = async () => {
      let list = (currentConfig.folders || "").split(/\r?\n|;/).map(s => s.trim()).filter(Boolean);
      if (cb.checked && !list.some(f => f.toLowerCase() === path.toLowerCase())) {
        list.push(path);
      } else if (!cb.checked) {
        list = list.filter(f => f.toLowerCase() !== path.toLowerCase());
      }
      const joined = list.join("\n");
      await setSetting("folders", joined);
      document.getElementById("folders").value = joined;
      renderFolderChips();
    };

    const lbl = document.createElement("span");
    lbl.textContent = title;

    const childrenBox = document.createElement("div");
    childrenBox.className = "tree-children";
    childrenBox.style.display = "none";
    let loaded = false;

    exp.onclick = async () => {
      if (!hasChildren) return;
      if (childrenBox.style.display === "none") {
        if (!loaded) {
          loaded = true;
          const children = await rpc("getFolderChildren", { path });
          if (Array.isArray(children)) {
            children.forEach(c => childrenBox.appendChild(createTreeNode(c.path, c.title, c.hasChildren)));
          }
        }
        childrenBox.style.display = "block";
        exp.textContent = "▾";
      } else {
        childrenBox.style.display = "none";
        exp.textContent = "▸";
      }
    };

    row.append(exp, cb, lbl);
    wrap.append(row, childrenBox);
    return wrap;
  }

  async function setSetting(key, value) {
    currentConfig[key] = String(value);
    const res = await rpc("setSetting", { key, value: String(value) });
    updateMatchBadge(res);
    if (key === "uiTheme") {
      document.documentElement.setAttribute("data-theme", value === "light" ? "light" : "dark");
    }
    if (key === "orientationFilter") {
      toggleAspectInputs(value);
    }
    if (key === "sdrWhiteNits") {
      document.getElementById("sdrNitsLabel").textContent = Number(value) === 0 ? "Auto" : `${value} nits`;
    }
    if (key === "transitionDurationMs") {
      document.getElementById("fadeMsLabel").textContent = `${value} ms`;
    }
  }

  function toggleAspectInputs(mode) {
    const show = mode === "custom_ratio";
    document.getElementById("aspectRangeFields").style.display = show ? "flex" : "none";
    document.getElementById("aspectRangeMaxFields").style.display = show ? "flex" : "none";
  }

  function bindAllSettingsInputs() {
    document.querySelectorAll("[data-setting]").forEach((el) => {
      const key = el.getAttribute("data-setting");
      const val = currentConfig[key];
      if (el.type === "checkbox") {
        el.checked = String(val).toLowerCase() === "true";
        el.addEventListener("change", () => setSetting(key, el.checked ? "true" : "false"));
      } else {
        if (val !== undefined) el.value = val;
        const evt = el.tagName === "SELECT" || el.type === "range" || el.type === "color" ? "input" : "change";
        el.addEventListener(evt, () => setSetting(key, el.value));
      }
    });

    document.documentElement.setAttribute("data-theme", currentConfig.uiTheme === "light" ? "light" : "dark");
    toggleAspectInputs(currentConfig.orientationFilter || "all");
    const nits = Number(currentConfig.sdrWhiteNits || 0);
    document.getElementById("sdrNitsLabel").textContent = nits === 0 ? "Auto" : `${nits} nits`;
    document.getElementById("fadeMsLabel").textContent = `${currentConfig.transitionDurationMs || 1200} ms`;

    const shuffleEl = document.getElementById("shufflePhotosToggle");
    if (shuffleEl) {
      const orderVal = String(currentConfig.order ?? "1").toLowerCase();
      shuffleEl.checked = orderVal === "1" || orderVal === "random";
      shuffleEl.addEventListener("change", () => setSetting("order", shuffleEl.checked ? "1" : "0"));
    }
  }

  function renderMonitors(monitors) {
    const box = document.getElementById("monitorColorList");
    box.innerHTML = "";
    if (!Array.isArray(monitors) || monitors.length === 0) {
      box.innerHTML = `<div class="muted">No DXGI display information available.</div>`;
      return;
    }
    monitors.forEach((m, idx) => {
      const card = document.createElement("div");
      card.className = "monitor-card";
      card.innerHTML = `
        <strong>Display ${idx + 1}</strong> (${m.DeviceName || "Unknown"})<br/>
        <span class="badge ${m.IsHdrEnabled ? "badge-accent" : ""}">${m.IsHdrEnabled ? "Windows HDR Enabled" : "SDR Mode"}</span>
        <div class="hint mt-sm">${m.BitsPerColor}-bit • SDR White Level: ${Math.round(m.SdrWhiteNits)} nits</div>
      `;
      box.appendChild(card);
    });
  }

  function setupTabsAndSearch() {
    const tabs = document.querySelectorAll(".nav-tab");
    const panels = document.querySelectorAll(".tab-panel");
    const pageTitle = document.getElementById("pageTitle");

    tabs.forEach((tab) => {
      tab.addEventListener("click", () => {
        tabs.forEach(t => t.classList.remove("active"));
        panels.forEach(p => p.classList.remove("active"));
        tab.classList.add("active");
        const target = document.getElementById(tab.getAttribute("data-tab"));
        if (target) target.classList.add("active");
        pageTitle.textContent = tab.textContent.trim();
      });
    });

    document.getElementById("settingsSearch").addEventListener("input", (e) => {
      const q = e.target.value.trim().toLowerCase();
      if (!q) return;
      for (const panel of panels) {
        if (panel.textContent.toLowerCase().includes(q)) {
          const matchingTab = document.querySelector(`.nav-tab[data-tab="${panel.id}"]`);
          if (matchingTab) matchingTab.click();
          break;
        }
      }
    });
  }

  function setupButtons() {
    document.getElementById("btnAddFolder").onclick = async () => {
      const res = await rpc("addFolder");
      if (res && res.folders !== undefined) {
        currentConfig.folders = res.folders;
        document.getElementById("folders").value = res.folders;
        renderFolderChips();
      }
    };

    document.getElementById("btnApplyFilter").onclick = async () => {
      const errEl = document.getElementById("filterErrorMsg");
      errEl.textContent = "";
      const res = await rpc("applyFilter", {
        orientationFilter: document.getElementById("orientationFilter").value,
        minAspectRatio: Number(document.getElementById("minAspectRatio").value || 0),
        maxAspectRatio: Number(document.getElementById("maxAspectRatio").value || 0),
        useFilter: document.getElementById("useFilter").checked,
        filterSql: document.getElementById("filter").value
      });
      if (res.ok) updateMatchBadge(res);
      else errEl.textContent = res.error || "Invalid filter SQL.";
    };

    document.getElementById("btnClearFilter").onclick = async () => {
      document.getElementById("useFilter").checked = false;
      document.getElementById("filter").value = "";
      await setSetting("useFilter", "false");
      await setSetting("filter", "");
      const res = await rpc("applyFilter", {
        orientationFilter: document.getElementById("orientationFilter").value,
        useFilter: false,
        filterSql: ""
      });
      updateMatchBadge(res);
    };

    document.getElementById("btnBrowseEditor").onclick = async () => {
      const res = await rpc("browseFile", { filter: "Executables (*.exe)|*.exe|All files (*.*)|*.*" });
      if (res && res.path) {
        document.getElementById("externalEditor").value = res.path;
        await setSetting("externalEditor", res.path);
      }
    };

    document.getElementById("btnResetWallpaper").onclick = () => rpc("resetWallpaper");
    document.getElementById("btnOpenAppData").onclick = () => rpc("openAppData");
    document.getElementById("btnTestScreensaver").onclick = () => rpc("testScreensaver");
    document.getElementById("btnSetDefaultScreensaver").onclick = async () => {
      const btn = document.getElementById("btnSetDefaultScreensaver");
      const res = await rpc("setAsDefaultScreensaver");
      btn.textContent = res && res.ok ? "Default Screensaver Set ✓" : "Failed to Set Default";
      setTimeout(() => { btn.textContent = "Set as Default Screensaver"; }, 3000);
    };
    document.getElementById("btnSaveClose").onclick = () => rpc("saveAndClose");

    document.getElementById("btnCheckUpdates").onclick = async () => {
      const status = document.getElementById("updateStatusText");
      status.textContent = "Checking GitHub Releases...";
      const res = await rpc("checkUpdates");
      if (!res.ok) status.textContent = `Check failed: ${res.error}`;
      else if (res.isNewer) status.innerHTML = `New version ${res.latestVersion} available! <a href="#" id="openRelLink">Open Release</a>`;
      else status.textContent = `You are up to date (${res.latestVersion || "latest"}).`;
      const link = document.getElementById("openRelLink");
      if (link) link.onclick = (e) => { e.preventDefault(); rpc("openExternal", { url: res.url }); };
    };
  }

  async function init() {
    setupTabsAndSearch();
    setupButtons();
    const data = await rpc("init");
    if (data && data.config) {
      currentConfig = data.config;
      document.getElementById("appVersion").textContent = data.version || "5.0";
      bindAllSettingsInputs();
      renderFolderChips();
      renderMonitors(data.monitors);
      updateMatchBadge(data);
      loadFolderTree();
    }
  }

  document.addEventListener("DOMContentLoaded", init);
})();
