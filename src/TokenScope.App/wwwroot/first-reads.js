// The opening overview shows its first balances from two answers. This is the first script that the browser
// runs, so both are asked for while the page and the other scripts are still being read. providers.js takes
// the answers over; neither is asked for twice.
(() => {
  const query = new URLSearchParams(location.search), fragment = new URLSearchParams(location.hash.slice(1));
  if ((query.get("view") || fragment.get("view") || "full") !== "full" || query.has("supplier")) return;
  let token;
  try {
    token = fragment.get("token") || sessionStorage.getItem("tokenscope-token");
    // A reload returns to the supplier it was on. Only the overview needs these two.
    const view = performance.getEntriesByType("navigation")[0]?.type === "reload"
      && sessionStorage.getItem("tokenscope-view-session-v1");
    if (view && view !== "overview") return;
  } catch { /* no session storage: the address alone decides */ }
  if (!token) return;
  const reads = new Map();
  function send(path, headers = {}) {
    const controller = new AbortController();
    const response = fetch(path, { cache: "no-store", signal: controller.signal,
      headers: { "X-TokenScope-Token": token, "Content-Type": "application/json", ...headers } });
    response.catch(() => { /* the caller that takes it over asks again */ });
    reads.set(path, { at: Date.now(), headers: JSON.stringify(headers), response, abort: () => controller.abort() });
  }
  send("/api/v1/overview/bootstrap?" + new URLSearchParams({ tz: Intl.DateTimeFormat().resolvedOptions().timeZone }),
    { "X-TokenScope-QuickLook": "1", "X-TokenScope-Quota": "1", "X-TokenScope-History-Refs": "1" });
  if (!document.hidden) send("/api/v1/overview/hero-estimates");
  // Handed over once, to the first caller that wants exactly this, and only while it is still a first answer.
  window.takeFirstRead = (path, headers = {}) => {
    const read = reads.get(path);
    if (!read) return null;
    reads.delete(path);
    if (Date.now() - read.at < 10000 && read.headers === JSON.stringify(headers)) return read;
    read.abort();
    return null;
  };
})();
