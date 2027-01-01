import path from "node:path";

/** Compatibility default for direct Pi Web launches; the WPF host sets both environment variables. */
export const LEGACY_WIKI_ROOT = "D:\\Stellari\\Wiki";

export function resolveWikiDataRoot(kind: "wiki" | "knowledge", env: NodeJS.ProcessEnv = process.env): string {
  const variable = kind === "wiki" ? "STELLARIS_WIKI_PATH" : "STELLARIS_KNOWLEDGE_PATH";
  return path.resolve(env[variable]?.trim() || LEGACY_WIKI_ROOT);
}
