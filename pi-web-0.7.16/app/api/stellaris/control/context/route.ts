import { NextResponse } from "next/server";
import { invalidateSessionListCache } from "@/lib/session-reader";
import { getStellarisContextRevision, setStellarisContext } from "@/lib/stellaris-context";

export async function POST(request: Request) {
  try {
    const body = await request.json() as {
      v?: number;
      revision?: unknown;
      displayName?: unknown;
      archiveDirectory?: unknown;
      clear?: unknown;
    };
    if (body.v !== 1) {
      return NextResponse.json({ error: "v=1 is required." }, { status: 400 });
    }
    const requestedRevision = typeof body.revision === "number" ? body.revision : 0;
    const context = setStellarisContext(body.clear === true ? null : body, requestedRevision);
    invalidateSessionListCache();
    return NextResponse.json({
      v: 1,
      revision: getStellarisContextRevision(),
      displayName: context?.displayName ?? null,
      archiveDirectory: context?.archiveDirectory ?? null,
    });
  } catch (error) {
    return NextResponse.json(
      { error: error instanceof Error ? error.message : String(error) },
      { status: 400 },
    );
  }
}
