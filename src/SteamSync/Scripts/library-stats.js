// The Library window's live stats: CPU and GPU use with their temperatures, memory and the Windows drive, drawn in the
// site's header right after the Gaming Enjoyer logo. The app (LiveStats) sends the numbers every 2 seconds as
// { type: "ge-stats", ... }; this only draws them. Colours come from the site's own variables, so it follows the
// light and dark themes. It hides itself on narrow windows, where the header has no room.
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
    .ge-stats .row.none { display: none; }
    .ge-stats.compact [data-row="ram"] .extra, .ge-stats.compact [data-row="disk"] .extra { display: none; }
    .ge-stats.hidden { display: none; }
    .site-header .brand-name { white-space: nowrap; }
    @media (max-width: 1100px) { .ge-stats { display: none; } }`;

  const rows = ["cpu", "gpu", "ram", "disk"];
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
      row.className = "row none";
      row.dataset.row = id;
      row.innerHTML = `<span class="label">${id.toUpperCase()}</span><span class="bar"><span class="fill"></span></span><span class="pct"></span><span class="extra"></span>`;
      panel.appendChild(row);
    }
    brand.after(panel);
    return panel;
  };

  // The header's buttons sit to the right, and how much room they leave depends on the page and the window: when the
  // panel would run under them, it drops the GB figures (temperatures stay), and hides when even that doesn't fit.
  const fit = () => {
    if (!panel) return;
    const nav = document.querySelector(".site-header .nav-actions, .site-header nav");
    panel.classList.remove("compact", "hidden");
    if (!nav || getComputedStyle(nav).display === "none") return;
    const overlaps = () => panel.getBoundingClientRect().right > nav.getBoundingClientRect().left - 8;
    if (overlaps()) panel.classList.add("compact");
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

  chrome.webview.addEventListener("message", (e) => {
    const s = e.data;
    if (s?.type !== "ge-stats" || !ensure()) return;
    panel.title = "This PC: CPU and GPU use with their temperatures, memory, and the Windows drive";
    setRow("cpu", s.cpu_pct, temp(s.cpu_temp_c), s.cpu_temp_c == null ? "" : level(s.cpu_temp_c, 75, 85));
    setRow("gpu", s.gpu_pct, temp(s.gpu_temp_c), s.gpu_temp_c == null ? "" : level(s.gpu_temp_c, 75, 83));
    setRow("ram", s.mem_pct, gb(s.mem_used_gb, s.mem_total_gb));
    setRow("disk", s.disk_pct, gb(s.disk_used_gb, s.disk_total_gb));
    fit();
  });
})();
