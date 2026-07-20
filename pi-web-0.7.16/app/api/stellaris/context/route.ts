import { NextResponse } from "next/server";
import { getStellarisContext, getStellarisContextRevision } from "@/lib/stellaris-context";

export const dynamic = "force-dynamic";

export async function GET() {
  const context = getStellarisContext();
  return NextResponse.json({
    v: 1,
    revision: getStellarisContextRevision(),
    displayName: context?.displayName ?? null,
    archiveDirectory: context?.archiveDirectory ?? null,
    locked: context !== null,
  });
}
