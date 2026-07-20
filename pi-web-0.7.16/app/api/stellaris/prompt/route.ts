import { NextResponse } from "next/server";
import { reloadAllRpcSessions } from "@/lib/rpc-manager";
import {
  getStellarisPromptPath,
  readStellarisPrompt,
  writeStellarisPrompt,
} from "@/lib/stellaris-prompt";

export const dynamic = "force-dynamic";

export async function GET() {
  return NextResponse.json({
    v: 1,
    prompt: readStellarisPrompt(),
    path: getStellarisPromptPath(),
  });
}

export async function PUT(request: Request) {
  try {
    const body = await request.json() as { v?: number; prompt?: unknown };
    if (body.v !== 1 || typeof body.prompt !== "string") {
      return NextResponse.json({ error: "v=1 and prompt are required." }, { status: 400 });
    }
    const prompt = writeStellarisPrompt(body.prompt);
    const reloaded = await reloadAllRpcSessions();
    return NextResponse.json({ v: 1, prompt, reloaded });
  } catch (error) {
    return NextResponse.json(
      { error: error instanceof Error ? error.message : String(error) },
      { status: 400 },
    );
  }
}
