import { existsSync, mkdirSync } from "fs";
import path from "path";

export const STELLARIS_CONTROL_VERSION = 1;

export interface StellarisContext {
  v: number;
  revision: number;
  displayName: string;
  archiveDirectory: string;
  sessionsDirectory: string;
}

declare global {
  var __stellarisContext: StellarisContext | null | undefined;
  var __stellarisContextRevision: number | undefined;
}

function normalized(value: string): string {
  return path.resolve(value);
}

export function getStellarisContext(): StellarisContext | null {
  return globalThis.__stellarisContext ?? null;
}

export function getStellarisContextRevision(): number {
  return getStellarisContext()?.revision ?? globalThis.__stellarisContextRevision ?? 0;
}

export function requireStellarisContext(): StellarisContext {
  const context = getStellarisContext();
  if (!context) throw new Error("No Stellaris save is currently selected.");
  return context;
}

export function setStellarisContext(
  value: { v?: number; revision?: unknown; displayName?: unknown; archiveDirectory?: unknown } | null,
  clearedRevision = 0,
): StellarisContext | null {
  if (value === null) {
    globalThis.__stellarisContext = null;
    globalThis.__stellarisContextRevision = clearedRevision;
    return null;
  }
  if (value.v !== STELLARIS_CONTROL_VERSION) {
    throw new Error(`Unsupported control protocol version: ${String(value.v)}`);
  }
  const displayName = typeof value.displayName === "string" ? value.displayName.trim() : "";
  const archiveValue = typeof value.archiveDirectory === "string" ? value.archiveDirectory.trim() : "";
  const revision = typeof value.revision === "number"
    && Number.isSafeInteger(value.revision)
    && value.revision >= 0
    ? value.revision
    : 0;
  if (!displayName || !archiveValue || !path.isAbsolute(archiveValue)) {
    throw new Error("displayName and an absolute archiveDirectory are required.");
  }

  const archiveDirectory = normalized(archiveValue);
  if (!existsSync(archiveDirectory)) mkdirSync(archiveDirectory, { recursive: true });
  const sessionsDirectory = path.join(archiveDirectory, ".pi", "sessions");
  mkdirSync(sessionsDirectory, { recursive: true });

  const context: StellarisContext = {
    v: STELLARIS_CONTROL_VERSION,
    revision,
    displayName,
    archiveDirectory,
    sessionsDirectory,
  };
  globalThis.__stellarisContext = context;
  globalThis.__stellarisContextRevision = revision;
  return context;
}

export function samePath(left: string, right: string): boolean {
  const a = normalized(left);
  const b = normalized(right);
  return process.platform === "win32"
    ? a.localeCompare(b, undefined, { sensitivity: "accent" }) === 0
    : a === b;
}

export function isPathInside(candidate: string, root: string): boolean {
  const relative = path.relative(normalized(root), normalized(candidate));
  return relative === "" || (!relative.startsWith("..") && !path.isAbsolute(relative));
}
