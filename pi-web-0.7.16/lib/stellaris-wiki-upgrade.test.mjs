import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

// Child process models a restarted Pi Web host and prevents the Wiki watcher's
// lifetime from leaking into the test runner. Both actual query entry points run.
test("both query tools read the selected dataset, leaving the old dataset untouched", () => {
  const base = mkdtempSync(join(tmpdir(), "stellaris-wiki-upgrade-"));
  const legacy = join(base, "Stellari", "Wiki");
  const selected = join(base, "Stellaris", "银河 Wiki");
  function makeFixture(root, label, id) {
    mkdirSync(join(root, "source"), { recursive: true });
    writeFileSync(join(root, "facts.json"), JSON.stringify({ technologies: { [label]: { name: label } } }));
    writeFileSync(join(root, "source", "fixture.xml"),
      `<mediawiki><page><title>${label}</title><ns>0</ns><id>${id}</id><revision><id>1</id><timestamp>2020-01-01T00:00:00Z</timestamp><text xml:space="preserve">${label} text</text></revision></page></mediawiki>`);
  }
  try {
    makeFixture(legacy, "LegacyOnly", 1);
    makeFixture(selected, "SelectedOnly", 2);
    const oldJson = readFileSync(join(legacy, "facts.json"));
    const oldXml = readFileSync(join(legacy, "source", "fixture.xml"));

    const script = `
      import { createJiti } from "jiti";
      import { pathToFileURL } from "node:url";
      import { writeFileSync } from "node:fs";
      const jiti = createJiti(pathToFileURL(process.cwd() + "/lib/stellaris-wiki-upgrade.test.mjs").href);
      const wiki = await jiti.import("./stellaris-wiki-query.ts");
      const knowledge = await jiti.import("./stellaris-knowledge-query.ts");
      const results = {
        wiki: await wiki.executeStellarisWikiQuery({action:"get", id:"2"}),
        knowledge: knowledge.executeStellarisKnowledgeQuery({action:"search",query:"SelectedOnly"}),
      };
      writeFileSync(process.env.WIKI_TEST_RESULT, JSON.stringify(results), "utf8");
      process.exit(0);
    `;
    const resultFile = join(base, "results.json");
    const child = spawnSync(process.execPath, ["--input-type=module", "-e", script], {
      cwd: new URL("../", import.meta.url),
      env: { ...process.env, STELLARIS_WIKI_PATH: selected, STELLARIS_KNOWLEDGE_PATH: selected, WIKI_TEST_RESULT: resultFile },
      encoding: "utf8", timeout: 30_000,
    });
    assert.equal(child.status, 0, child.error?.message ?? child.stderr);
    const results = JSON.parse(readFileSync(resultFile, "utf8"));
    assert.equal(results.wiki.status, "ready", JSON.stringify(results.wiki));
    assert.equal(results.knowledge.status, "ready", JSON.stringify(results.knowledge));
    assert.match(JSON.stringify(results.wiki.data), /SelectedOnly/);
    assert.match(JSON.stringify(results.knowledge.data), /SelectedOnly/);
    assert.doesNotMatch(JSON.stringify(results), /LegacyOnly/);
    assert.deepEqual(readFileSync(join(legacy, "facts.json")), oldJson);
    assert.deepEqual(readFileSync(join(legacy, "source", "fixture.xml")), oldXml);
    assert.equal(existsSync(join(legacy, "parsed")), false);
  } finally {
    rmSync(base, { recursive: true, force: true });
  }
});
