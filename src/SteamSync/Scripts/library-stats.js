// The Library window's live stats: CPU and GPU use with their temperatures, memory, the Windows drive, and how hard the
// running game's drive is reading and writing, drawn in the site's header right after the Gaming Enjoyer logo. The app (LiveStats) sends the
// numbers every 2 seconds as { type: "ge-stats", ... }; this only draws them. Colours come from the site's own variables,
// so it follows the light and dark themes. It hides itself on narrow windows, where the header has no room.
(() => {
  "use strict";
  const hosts = __HOSTS__;
  if (window.top !== window || !window.chrome?.webview || !hosts.includes(location.hostname.toLowerCase())) return;

  const css = `
    .ge-stats { display: grid; grid-template-columns: auto auto; gap: 3px 14px; margin-left: 6px; padding: 5px 12px;
      border: 1px solid var(--border-soft, rgba(255,255,255,.08)); border-radius: 10px; font-size: 11px; line-height: 14px;
      font-variant-numeric: tabular-nums; color: var(--muted, #8b93a7); white-space: nowrap; flex: none; }
    .ge-stats .row { display: grid; grid-template-columns: 30px 36px 30px auto; align-items: center; gap: 6px; }
    .ge-stats .label { font-weight: 600; letter-spacing: .02em; }
    .ge-stats .bar { display: block; height: 4px; border-radius: 2px; background: var(--border, rgba(255,255,255,.12)); overflow: hidden; }
    .ge-stats .fill { display: block; height: 100%; width: 0; border-radius: 2px; background: #8b7cf6; transition: width .4s ease; }
    .ge-stats .fill.warm { background: #f5a623; } .ge-stats .fill.hot { background: #ef4444; }
    .ge-stats .pct { color: var(--text, #e7e9ee); text-align: right; font-weight: 600; }
    .ge-stats .extra.warm { color: #f5a623; } .ge-stats .extra.hot { color: #ef4444; font-weight: 600; }
    .ge-stats .row.io { grid-template-columns: 54px 36px 30px auto; }
    .ge-stats .fill.idle { background: var(--muted, #8b93a7); } .ge-stats .fill.low { background: #22c55e; }
    .ge-stats .fill.busy { background: #eab308; }
    .ge-stats [data-row="cpu"] { grid-area: 1 / 1; } .ge-stats [data-row="gpu"] { grid-area: 1 / 2; } .ge-stats [data-row="read"] { grid-area: 1 / 3; }
    .ge-stats [data-row="ram"] { grid-area: 2 / 1; } .ge-stats [data-row="disk"] { grid-area: 2 / 2; } .ge-stats [data-row="write"] { grid-area: 2 / 3; }
    .ge-stats .row.none { display: none; }
    .ge-stats.compact [data-row="ram"] .extra, .ge-stats.compact [data-row="disk"] .extra { display: none; }
    .ge-stats.no-io .row.io { display: none; }
    .ge-stats.hidden { display: none; }
    .site-header .brand-name { white-space: nowrap; }
    @media (max-width: 1100px) { .ge-stats { display: none; } }`;

  // Each row has its own cell, so one that can't be read leaves a gap instead of moving the others. READ and WRITE are
  // a third column, which only exists while they show.
  const rows = ["cpu", "gpu", "read", "ram", "disk", "write"];
  const io = { read: true, write: true };
  let panel = null;

  const ensure = () => {
    if (panel?.isConnected) return panel;
    const brand = document.querySelector(".site-header .brand, header .brand");
    if (!brand) return null;
    if (!document.getElementById("ge-stats-style")) {
      const style = document.createElement("style");
      style.id = "ge-stats-style";
      style.textContent = css;
      document.head.appendChild(style);
    }
    panel = document.createElement("div");
    panel.className = "ge-stats";
    panel.setAttribute("aria-label", "This PC");
    for (const id of rows) {
      const row = document.createElement("div");
      row.className = io[id] ? "row io none" : "row none";
      row.dataset.row = id;
      row.innerHTML = `<span class="label">${id.toUpperCase()}</span><span class="bar"><span class="fill"></span></span><span class="pct"></span><span class="extra"></span>`;
      panel.appendChild(row);
    }
    brand.after(panel);
    return panel;
  };

  // The header's buttons sit to the right, and how much room they leave depends on the page and the window: when the
  // panel would run under them, it drops the GB figures (temperatures stay), then the read and write speeds, and hides
  // when even that doesn't fit.
  const fit = () => {
    if (!panel) return;
    const nav = document.querySelector(".site-header .nav-actions, .site-header nav");
    panel.classList.remove("compact", "no-io", "hidden");
    if (!nav || getComputedStyle(nav).display === "none") return;
    const overlaps = () => panel.getBoundingClientRect().right > nav.getBoundingClientRect().left - 8;
    if (overlaps()) panel.classList.add("compact");
    if (overlaps()) panel.classList.add("no-io");
    if (overlaps()) panel.classList.add("hidden");
  };
  window.addEventListener("resize", fit);

  const level = (value, warm, hot) => value >= hot ? "hot" : value >= warm ? "warm" : "";

  const setRow = (id, pct, extra, extraLevel) => {
    const row = panel.querySelector(`[data-row="${id}"]`);
    if (pct == null) { row.classList.add("none"); return; }
    row.classList.remove("none");
    const fill = row.querySelector(".fill");
    fill.style.width = `${Math.max(0, Math.min(100, pct))}%`;
    fill.className = `fill ${level(pct, 70, 90)}`;
    row.querySelector(".pct").textContent = `${pct}%`;
    const extraCell = row.querySelector(".extra");
    extraCell.textContent = extra ?? "";
    extraCell.className = `extra ${extraLevel ?? ""}`;
  };

  const temp = (c) => c == null ? null : `${c}°C`;
  const gb = (used, total) => used == null || total == null ? null : `${used}/${total} GB`;

  // Bytes a second as [number, unit], at most four digits: 0–999 KB/s, 1.0–9.9 MB/s, 10–999 MB/s, then GB/s.
  const speed = (bps) => {
    const kb = bps / 1024, mb = kb / 1024;
    if (kb < 999.5) return [`${Math.round(kb)}`, "KB/s"];
    if (mb < 9.95) return [mb.toFixed(1), "MB/s"];
    if (mb < 999.5) return [`${Math.round(mb)}`, "MB/s"];
    return [(mb / 1024).toFixed(1), "GB/s"];
  };

  // READ and WRITE are the running game's drive (with none running, the Windows drive), named in their labels. The bar
  // is how close the drive is to maxed out: its speed now as a share of the fastest that disk has been seen to go (pct,
  // from the app). Grey while idle (under 1 MB/s), then green, yellow from 70%, red from 90%; a sliver stays visible
  // while it's busy at all.
  const MB = 1024 * 1024;
  const rateLevel = (bps, pct) => bps < MB ? "idle" : pct >= 90 ? "hot" : pct >= 70 ? "busy" : "low";

  const setRate = (id, s) => {
    const row = panel.querySelector(`[data-row="${id}"]`);
    const bps = s[`disk_${id}_bps`], pct = s[`disk_${id}_pct`] ?? 0, peak = s[`disk_${id}_peak_bps`];
    row.classList.toggle("none", bps == null);
    if (bps == null) return;
    const fill = row.querySelector(".fill");
    fill.style.width = `${Math.max(pct, bps >= MB ? 3 : 0)}%`;
    fill.className = `fill ${rateLevel(bps, pct)}`;
    const [number, unit] = speed(bps);
    row.querySelector(".label").textContent = `${s.io_drive} ${id.toUpperCase()}`;
    row.querySelector(".pct").textContent = number;
    row.querySelector(".extra").textContent = unit;
    const whose = s.io_game ? `${s.io_game}'s drive` : "the Windows drive (no game running)";
    const doing = id === "read" ? ["Reading", "read"] : ["Writing", "written"];
    const active = s.disk_active_pct == null ? "" : ` Busy ${s.disk_active_pct}% of the time (Task Manager's "Active time").`;
    row.title = `${s.io_drive} is ${whose}. ${doing[0]} ${number} ${unit}: ${pct}% of the fastest this disk has ${doing[1]}`
      + ` (${speed(peak).join(" ")}).${active} Grey when idle, green, yellow from 70%, red from 90%.`;
  };

  chrome.webview.addEventListener("message", (e) => {
    const s = e.data;
    if (s?.type !== "ge-stats" || !ensure()) return;
    panel.title = "This PC: CPU and GPU use with their temperatures, memory, the Windows drive, and how hard the game's drive reads and writes";
    setRow("cpu", s.cpu_pct, temp(s.cpu_temp_c), s.cpu_temp_c == null ? "" : level(s.cpu_temp_c, 75, 85));
    setRow("gpu", s.gpu_pct, temp(s.gpu_temp_c), s.gpu_temp_c == null ? "" : level(s.gpu_temp_c, 75, 83));
    setRow("ram", s.mem_pct, gb(s.mem_used_gb, s.mem_total_gb));
    setRow("disk", s.disk_pct, gb(s.disk_used_gb, s.disk_total_gb));
    setRate("read", s);
    setRate("write", s);
    fit();
  });
})();
