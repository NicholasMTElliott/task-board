// Routes (hash): #/                          → first project
//                #/p/{project}               → project home
//                #/p/{project}/c/{id}        → ticket
//                #/p/{project}/c/{id}/full   → ticket, Full card view (view: "full")
//                #/p/{project}/new           → New card page (isNew)
//                #/p/{project}/workers       → the Workers screen (workers)
export type Route = { project?: string; card?: string; view?: "full"; isNew?: boolean; workers?: boolean };

export function parseHash(): Route {
  const parts = location.hash.replace(/^#\/?/, "").split("/").map(decodeURIComponent);
  const project = parts[0] === "p" ? parts[1] : undefined;
  const card = parts[2] === "c" ? parts[3] : undefined;
  return {
    project,
    card,
    view: card && parts[4] === "full" ? "full" : undefined,
    isNew: project && parts[2] === "new" ? true : undefined,
    workers: project && parts[2] === "workers" ? true : undefined,
  };
}

export const go = (project: string, card?: string) => {
  location.hash = `#/p/${encodeURIComponent(project)}` + (card ? `/c/${encodeURIComponent(card)}` : "");
};
