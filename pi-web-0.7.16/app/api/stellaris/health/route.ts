import { NextResponse } from "next/server";
import { getRunningRpcSessionIds } from "@/lib/rpc-manager";

export const dynamic = "force-dynamic";

export async function GET() {
  return NextResponse.json({
    v: 1,
    version: process.env.NEXT_PUBLIC_APP_VERSION ?? "0.7.16",
    ready: true,
    activeRuns: getRunningRpcSessionIds().length,
  });
}
