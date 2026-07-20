import { NextResponse } from "next/server";
import { allowFileRoot } from "@/lib/file-access";
import { requireStellarisContext } from "@/lib/stellaris-context";

export async function POST() {
  try {
    const context = requireStellarisContext();
    allowFileRoot(context.archiveDirectory);
    return NextResponse.json({ cwd: context.archiveDirectory, locked: true });
  } catch (error) {
    return NextResponse.json(
      { error: error instanceof Error ? error.message : String(error) },
      { status: 409 },
    );
  }
}
