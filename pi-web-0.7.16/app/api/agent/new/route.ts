import { NextResponse } from "next/server";
import { existsSync } from "fs";
import { allowFileRoot } from "@/lib/file-access";
import { invalidateSessionListCache } from "@/lib/session-reader";
import { startRpcSession } from "@/lib/rpc-manager";
import { requireStellarisContext, samePath } from "@/lib/stellaris-context";
// POST /api/agent/new  body: { cwd: string; type: string; message?: string; ... }
// Spawns a brand-new pi session. Most calls immediately send the first command;
// type:"ensure_session" only creates the runtime so clients can query commands.
// Returns { sessionId, data } where sessionId is pi's real session id.
export async function POST(req: Request) {
  try {
    const body = await req.json() as { cwd?: string; [key: string]: unknown };
    const { cwd: requestedCwd, ...command } = body;
    const context = requireStellarisContext();
    const cwd = context.archiveDirectory;

    if (!requestedCwd || typeof requestedCwd !== "string") {
      return NextResponse.json({ error: "cwd is required", code: "session_start_failed" }, { status: 400 });
    }
    if (!samePath(requestedCwd, cwd)) {
      return NextResponse.json(
        {
          error: "The active Stellaris save changed. Refreshing the save context is required.",
          code: "context_mismatch",
        },
        { status: 409 },
      );
    }
    if (!existsSync(cwd)) {
      return NextResponse.json({
        error: "The active save archive directory does not exist.",
        code: "session_start_failed",
      }, { status: 400 });
    }

    // Use a one-time key so startRpcSession's lock doesn't conflict with real session ids
    const { provider, modelId, toolNames, thinkingLevel, ...promptCommand } = command as { provider?: string; modelId?: string; toolNames?: string[]; thinkingLevel?: string; [key: string]: unknown };

    const tempKey = `__new__${Date.now()}`;
    const { session, realSessionId } = await startRpcSession(tempKey, "", cwd, toolNames);

    // Keep the files-route allowed-roots cache (see app/api/files/[...path]/route.ts)
    // in sync so the new cwd is immediately readable via /api/files. Without this,
    // a file request under a brand-new cwd would 403 for up to the cache TTL.
    allowFileRoot(cwd);
    invalidateSessionListCache();

    // Apply pre-selected model before sending the prompt
    if (provider && modelId) {
      await session.send({ type: "set_model", provider, modelId });
    }

    // Apply pre-selected thinking level before sending the prompt
    if (thinkingLevel) {
      await session.send({ type: "set_thinking_level", level: thinkingLevel });
    }

    if (promptCommand.type === "ensure_session") {
      return NextResponse.json({ success: true, sessionId: realSessionId, data: null });
    }

    const result = await session.send(promptCommand);

    return NextResponse.json({ success: true, sessionId: realSessionId, data: result });
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    console.error(`[pi-web] agent/new failed code=session_start_failed: ${message}`);
    return NextResponse.json({ error: message, code: "session_start_failed" }, { status: 500 });
  }
}
