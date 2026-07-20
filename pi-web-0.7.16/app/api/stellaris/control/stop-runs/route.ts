import { NextResponse } from "next/server";
import { stopAllRpcSessions } from "@/lib/rpc-manager";

export async function POST(request: Request) {
  try {
    const body = await request.json() as { v?: number };
    if (body.v !== 1) {
      return NextResponse.json({ error: "v=1 is required." }, { status: 400 });
    }
    const stopped = await stopAllRpcSessions();
    return NextResponse.json({ v: 1, stopped });
  } catch {
    return NextResponse.json({ error: "A versioned JSON body is required." }, { status: 400 });
  }
}
