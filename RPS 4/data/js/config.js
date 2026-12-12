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
  let pollTimer = null;

  function updateSaveBadge(res, explicitState) {
    const el = document.getElementById("saveStatusBadge");
    if (!el) return;
    if (explicitState === "saving") {
      el.textContent = "Saving changes…";
      el.classList.remove("saved");
      return;
    }
    if (res && res.hasUnsavedChanges) {
      el.textContent = "Saving changes…";
      el.classList.remove("saved");
    } else if (res && res.savedAt) {
      el.textContent = `✓ Saved at ${res.savedAt} (auto-save on)`;
      el.classList.add("saved");
    } else {
      el.textContent = "✓ Auto-save active";
      el.classList.remove("saved");
    }
  }

  function updateMatchBadge(res) {
    if (!res) return;
    const total = res.totalCount ?? 0;
    const filtered = res.filterCount ?? 0;
    const pendingMeta = res.pendingMetadataCount ?? 0;
    const indexing = Boolean(res.isIndexing);

    const badge = document.getElementById("filterMatchBadge");
    if (badge) {
      badge.textContent = `Matching: ${filtered.toLocaleString()} of ${total.toLocaleString()}`;
    }

    const pill = document.getElementById("dbStatusBadge");
    if (pill) {
      pill.classList.toggle("indexing", indexing);
      if (indexing && total === 0) {
        pill.textContent = "Indexing folders…";
      } else if (indexing && pendingMeta > 0) {
        pill.textContent = `Indexing… ${filtered.toLocaleString()} / ${total.toLocaleString()} (${pendingMeta.toLocaleString()} meta left)`;
      } else if (indexing) {
        pill.textContent = `Scanning… ${filtered.toLocaleString()} / ${total.toLocaleString()} media`;
      } else {
        pill.textContent = `${filtered.toLocaleString()} / ${total.toLocaleString()} media ready`;
      }
    }
  }

  async function refreshIndexStatus() {
    if (document.hidden) return;
    const res = await rpc("getIndexStatus");
    if (res && res.ok) {
      updateMatchBadge(res);
      updateSaveBadge(res);
    }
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
    updateSaveBadge(null, "saving");
    const res = await rpc("setSetting", { key, value: String(value) });
    updateMatchBadge(res);
    updateSaveBadge(res);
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
        updateMatchBadge(res);
        updateSaveBadge(res);
      }
    };

    document.getElementById("btnApplyFilter").onclick = async () => {
      const errEl = document.getElementById("filterErrorMsg");
      errEl.textContent = "";
      updateSaveBadge(null, "saving");
      const res = await rpc("applyFilter", {
        orientationFilter: document.getElementById("orientationFilter").value,
        minAspectRatio: Number(document.getElementById("minAspectRatio").value || 0),
        maxAspectRatio: Number(document.getElementById("maxAspectRatio").value || 0),
        useFilter: document.getElementById("useFilter").checked,
        filterSql: document.getElementById("filter").value
      });
      if (res.ok) {
        updateMatchBadge(res);
        updateSaveBadge(res);
      } else {
        errEl.textContent = res.error || "Invalid filter SQL.";
      }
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
    document.getElementById("btnTestScreensaver").onclick = async () => {
      const res = await rpc("testScreensaver");
      updateSaveBadge(res);
    };
    document.getElementById("btnSetDefaultScreensaver").onclick = async () => {
      const btn = document.getElementById("btnSetDefaultScreensaver");
      const res = await rpc("setAsDefaultScreensaver");
      updateSaveBadge(res);
      btn.textContent = res && res.ok ? "Default Screensaver Set ✓" : "Failed to Set Default";
      setTimeout(() => { btn.textContent = "Set as Default Screensaver"; }, 3000);
    };
    document.getElementById("btnSave").onclick = async () => {
      const btn = document.getElementById("btnSave");
      updateSaveBadge(null, "saving");
      const res = await rpc("saveSettings");
      updateMatchBadge(res);
      updateSaveBadge(res);
      if (res && res.ok) {
        btn.textContent = "Saved ✓";
        setTimeout(() => { btn.textContent = "Save"; }, 1800);
      }
    };
    document.getElementById("btnClose").onclick = () => rpc("closeWindow");

    document.getElementById("btnTestWeather").onclick = async () => {
      const status = document.getElementById("idleWeatherStatus");
      status.textContent = "Checking…";
      status.classList.remove("error-text");
      const res = await rpc("idleTvWeatherPreview");
      if (res && res.ok) {
        status.textContent = `${res.label}: ${res.temperature}, ${res.description}`;
      } else {
        status.textContent = (res && res.error) || "Weather lookup failed.";
        status.classList.add("error-text");
      }
    };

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
      updateSaveBadge(data);

      if (!pollTimer) {
        pollTimer = setInterval(refreshIndexStatus, 1500);
        window.addEventListener("focus", refreshIndexStatus);
        document.addEventListener("visibilitychange", () => {
          if (!document.hidden) refreshIndexStatus();
        });
      }

      const treeDetails = document.querySelector("#tabFolders details");
      let treeLoaded = false;
      if (treeDetails) {
        treeDetails.addEventListener("toggle", () => {
          if (treeDetails.open && !treeLoaded) {
            treeLoaded = true;
            loadFolderTree();
          }
        });
      }
    }
  }

  document.addEventListener("DOMContentLoaded", init);
})();
