// "Restart to update" in the Library window, as Simple LLM shows it in its toolbar: once a new version has downloaded,
// the app (LibraryWindow.PostUpdateState) sends { type: "ge-update", version, current } and this puts a purple button
// first among the buttons at the right of the site's header. A click sends { type: "ge-update", action: "restart" }; the
// app installs the update and opens the Library again. It takes its size from the page's own buttons (.btn or .nav-btn),
// so it lines up with them on old and new pages.
(() => {
  "use strict";
  const hosts = __HOSTS__;
  if (window.top !== window || !window.chrome?.webview || !hosts.includes(location.hostname.toLowerCase())) return;

  const css = `
    .site-header .ge-update { background: #6d4aff; border-color: #8a6eff; color: #fff; font-weight: 600; white-space: nowrap;
      cursor: pointer; flex: none; }
    .site-header .ge-update:hover { background: #7b5cff; border-color: #a08bff; color: #fff; }
    .site-header .ge-update:disabled { opacity: .7; cursor: default; }`;

  let button = null;

  const ensure = () => {
    if (button?.isConnected) return button;
    const nav = document.querySelector(".site-header .nav-actions, .site-header nav");
    if (!nav) return null;
    if (!document.getElementById("ge-update-style")) {
      const style = document.createElement("style");
      style.id = "ge-update-style";
      style.textContent = css;
      document.head.appendChild(style);
    }
    const like = nav.querySelector("a.nav-btn, a.btn, button.nav-btn, button.btn");
    button = document.createElement("button");
    button.type = "button";
    button.className = `${like?.classList.contains("nav-btn") ? "nav-btn" : "btn"} ge-update`;
    button.textContent = "Restart to update";
    button.addEventListener("click", () => {
      button.disabled = true;
      button.textContent = "Restarting…";
      chrome.webview.postMessage({ type: "ge-update", action: "restart" });
    });
    nav.prepend(button);
    return button;
  };

  chrome.webview.addEventListener("message", (e) => {
    const s = e.data;
    if (s?.type !== "ge-update" || !s.version || !ensure()) return;
    button.title = `Gaming Enjoyer ${s.version} is ready (this is ${s.current}). Restarts the app and opens the Library again.`;
  });
})();
