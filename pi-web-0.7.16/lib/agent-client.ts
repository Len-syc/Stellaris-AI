// Client-side helper for POST /api/agent/[id].
//
// Every /api/agent route returns one of:
//   { success: true, data: <result> }
//   { error: string, code?: string } (non-2xx)
//
// Call sites previously repeated the same 5-line fetch block 13× in
// hooks/useAgentSession.ts. This helper collapses that down to one line.

export type AgentApiErrorCode =
  | "context_mismatch"
  | "session_start_failed"
  | "command_failed"
  | "event_stream_unavailable"
  | "prompt_failed"
  | string;

export class AgentApiError extends Error {
  constructor(
    message: string,
    public readonly code: AgentApiErrorCode,
    public readonly status: number,
  ) {
    super(message);
    this.name = "AgentApiError";
  }
}

export async function readAgentResponse<T = unknown>(res: Response): Promise<{
  success?: boolean;
  sessionId?: string;
  data?: T;
}> {
  const body = (await res.json().catch(() => ({}))) as {
    success?: boolean;
    sessionId?: string;
    data?: T;
    error?: string;
    code?: AgentApiErrorCode;
  };
  if (!res.ok || body.error) {
    throw new AgentApiError(
      body.error ?? `HTTP ${res.status}`,
      body.code ?? "command_failed",
      res.status,
    );
  }
  return body;
}

export async function sendAgentCommand<T = unknown>(
  sessionId: string,
  command: Record<string, unknown>,
): Promise<T> {
  const res = await fetch(`/api/agent/${encodeURIComponent(sessionId)}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(command),
  });
  const body = await readAgentResponse<T>(res);
  return body.data as T;
}
