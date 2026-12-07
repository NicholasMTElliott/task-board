// Typed client for the aiboard API (lambda/src/TaskBoard.Api). Auth is the Cloudflare Access
// cookie/header added by the edge; in local dev the API's DevUser stands in.

export type Project = { id: string; name: string };
export type Column = { name: string; gateType: string; pipelineOrder: number };
export type CardSummary = {
  id: string;
  title: string;
  column: string;
  labels: string[];
  assignees: string[];
  fields: Record<string, string>;
  parentId: string | null;
};
export type Comment = { author: string; body: string; createdAt: string; isAgent: boolean };
export type CardRef = { id: string; title: string | null; column?: string | null };
export type CardDetail = {
  card: CardSummary;
  body: string;
  comments: Comment[];
  parent: CardRef | null;
  children: CardRef[];
  blockedBy: CardRef[];
};

export class ApiError extends Error {
  constructor(public status: number, message: string) {
    super(message);
  }
}

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const res = await fetch(path, {
    method,
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
    credentials: "same-origin",
  });
  if (!res.ok) {
    let message = `${res.status} ${res.statusText}`;
    try {
      const j = await res.json();
      if (j?.error) message = j.error;
    } catch {
      /* not JSON */
    }
    if (res.status === 401) message = "You are signed out. Reload the page to sign in again.";
    throw new ApiError(res.status, message);
  }
  return res.status === 204 || res.status === 201 && res.headers.get("content-length") === "0"
    ? (undefined as T)
    : ((await res.json()) as T);
}

const p = (project: string) => `/api/projects/${encodeURIComponent(project)}`;

export const api = {
  me: () => call<{ name: string }>("GET", "/api/me"),
  workflow: () => call<Column[]>("GET", "/api/workflow"),
  projects: () => call<Project[]>("GET", "/api/projects"),
  createProject: (id: string, name: string) => call<Project>("POST", "/api/projects", { id, name }),
  cards: (project: string) => call<CardSummary[]>("GET", `${p(project)}/cards`),
  card: (project: string, id: string) => call<CardDetail>("GET", `${p(project)}/cards/${encodeURIComponent(id)}`),
  createCard: (project: string, req: { title: string; body: string; labels: string[]; parentId?: string }) =>
    call<{ id: string }>("POST", `${p(project)}/cards`, req),
  move: (project: string, id: string, column: string) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/move`, { column }),
  comment: (project: string, id: string, body: string) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/comments`, { body }),
};
