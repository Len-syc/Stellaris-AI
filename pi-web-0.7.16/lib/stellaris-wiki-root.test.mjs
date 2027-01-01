import assert from "node:assert/strict";
import { resolve } from "node:path";
import test from "node:test";
import { LEGACY_WIKI_ROOT, resolveWikiDataRoot } from "./stellaris-wiki-root.ts";

test("direct Pi Web retains the v0.4 default for both tools", () => {
  assert.equal(LEGACY_WIKI_ROOT, "D:\\Stellari\\Wiki");
  for (const kind of ["wiki", "knowledge"]) {
    assert.equal(resolveWikiDataRoot(kind, {}), resolve(LEGACY_WIKI_ROOT));
  }
});

test("the host's common Wiki root is used by both query modules", () => {
  const newRoot = resolve("data with spaces", "银河百科");
  const env = { STELLARIS_WIKI_PATH: newRoot, STELLARIS_KNOWLEDGE_PATH: newRoot };
  assert.equal(resolveWikiDataRoot("wiki", env), newRoot);
  assert.equal(resolveWikiDataRoot("knowledge", env), newRoot);
});

test("independent old environment overrides remain independent; no existence fallback", () => {
  const wiki = resolve("legacy-wiki");
  const knowledge = resolve("custom-knowledge");
  const env = { STELLARIS_WIKI_PATH: " " + wiki + " ", STELLARIS_KNOWLEDGE_PATH: knowledge };
  assert.equal(resolveWikiDataRoot("wiki", env), wiki);
  assert.equal(resolveWikiDataRoot("knowledge", env), knowledge);
  assert.equal(resolveWikiDataRoot("wiki", { STELLARIS_WIKI_PATH: " " }), resolve(LEGACY_WIKI_ROOT));
});
