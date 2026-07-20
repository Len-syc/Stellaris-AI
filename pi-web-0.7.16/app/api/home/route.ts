import { NextResponse } from "next/server";
import { getStellarisContext } from "@/lib/stellaris-context";

export async function GET() {
  const context = getStellarisContext();
  return NextResponse.json({
    home: context?.archiveDirectory ?? "",
    locked: context !== null,
  });
}
