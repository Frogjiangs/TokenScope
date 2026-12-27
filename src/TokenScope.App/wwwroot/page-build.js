// The address of this file names the build that the page belongs to, and every answer of the service names its own
// (DashboardPageFiles.cs). They differ when the program was replaced while the page was open. The page then starts anew
// as the new build, once nobody looks at it. It keeps what it shows as for any other start.
export function watchBuild({ document, reload, own = /\/build-([0-9a-f]+)\//.exec(import.meta.url)?.[1] }) {
  let replaced = false;
  const renew = () => { if (replaced && document.hidden) reload(); };
  document.addEventListener("visibilitychange", renew);
  return response => {
    const build = response.headers?.get("X-TokenScope-Page");
    if (replaced || !own || !build || build === own) return;
    replaced = true;
    renew();
  };
}
