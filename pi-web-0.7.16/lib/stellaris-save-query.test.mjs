import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, test } from "node:test";
import { DatabaseSync } from "node:sqlite";
import { createJiti } from "jiti";

const root = mkdtempSync(join(tmpdir(), "stellaris-save-query-"));
const campaign = join(root, "campaign-alpha");
const parsed = join(campaign, "parsed");
const indexes = join(parsed, "indexes");
mkdirSync(indexes, { recursive: true });

function createIndex(fileName, gameDate, alloyBalance, fleetPower) {
  const file = join(indexes, fileName);
  const db = new DatabaseSync(file);
  db.exec(`
    CREATE TABLE metadata(key TEXT PRIMARY KEY, value TEXT NOT NULL);
    CREATE TABLE entities(dataset TEXT,id TEXT,name TEXT,name_key TEXT,owner_id TEXT,parent_id TEXT,system_id TEXT,sort_value REAL,data_json TEXT,PRIMARY KEY(dataset,id));
    CREATE TABLE metrics(dataset TEXT,entity_id TEXT,key TEXT,value REAL,text_value TEXT,PRIMARY KEY(dataset,entity_id,key));
  `);
  const metadata = db.prepare("INSERT INTO metadata(key,value) VALUES(?,?)");
  for (const [key, value] of Object.entries({ profile_id: "campaign-alpha", player_country_id: "1", campaign_id: "campaign-42", game_date: gameDate, game_version: "4.0" })) metadata.run(key, value);
  const entity = db.prepare("INSERT INTO entities(dataset,id,name,name_key,owner_id,parent_id,system_id,sort_value,data_json) VALUES(?,?,?,?,?,?,?,?,?)");
  entity.run("economy", "1", "地球联合国", null, "1", null, null, alloyBalance, JSON.stringify({ country_id: "1", resources: { alloys: 100 }, monthly_balance: { alloys: alloyBalance } }));
  entity.run("fleets", "10", "第一舰队", null, "1", null, "100", fleetPower, JSON.stringify({ id: "10", owner_id: "1", system_id: "100", military_power: fleetPower, ship_count: 3 }));
  entity.run("fleets", "11", "第二舰队", null, "1", null, "101", 50, JSON.stringify({ id: "11", owner_id: "1", system_id: "101", military_power: 50, ship_count: 1 }));
  db.close();
}

createIndex("2201.01.01-old-schema1.sqlite3", "2201.01.01", 3, 100);
createIndex("2202.01.01-new-schema1.sqlite3", "2202.01.01", 8, 200);
writeFileSync(join(parsed, "index-manifest.json"), JSON.stringify({
  schemaVersion: 1,
  parserVersion: "stellaris-index-v1",
  currentFile: "2202.01.01-new-schema1.sqlite3",
  versions: [
    { fileName: "2202.01.01-new-schema1.sqlite3", gameDate: "2202.01.01", sourceFileName: "autosave_2202.01.01.sav", fingerprint: "b", parserVersion: "stellaris-index-v1", parsedAt: "2026-01-02T00:00:00Z", lengthBytes: 1 },
    { fileName: "2201.01.01-old-schema1.sqlite3", gameDate: "2201.01.01", sourceFileName: "autosave_2201.01.01.sav", fingerprint: "a", parserVersion: "stellaris-index-v1", parsedAt: "2026-01-01T00:00:00Z", lengthBytes: 1 },
  ],
}));
// Existing indexes written before enum string serialization use numeric state=2 for Ready.
writeFileSync(join(parsed, "index-status.json"), JSON.stringify({ state: 2 }));
mkdirSync(join(campaign, "snapshots"), { recursive: true });
writeFileSync(join(campaign, "campaign-binding.json"), JSON.stringify({ campaignId: "campaign-42" }));
writeFileSync(join(campaign, "snapshots", "snapshot-2202.02.01-1.json"), JSON.stringify({
  profile_id: "campaign-alpha",
  game_date: "2202.02.01",
  created_at: "2026-01-03T00:00:00Z",
  payload: {
    date: "2202.02.01",
    campaign_id: "campaign-42",
    economy: { resources: { alloys: 150 }, income: { alloys: 12 } },
    fleets: [{ fleet_uid: "10", name: "第一舰队", system_uid: "100", power: 240, ships: 4, role: "military" }],
  },
}));

const jiti = createJiti(import.meta.url);
const queryModule = await jiti.import("./stellaris-save-query.ts");

after(() => rmSync(root, { recursive: true, force: true }));

test("overview reports the current immutable index and live provenance", () => {
  const result = queryModule.executeStellarisSaveQuery(campaign, { action: "overview", dataset: "economy", source: "auto" });
  assert.equal(result.status, "ready");
  assert.equal(result.save_game_date, "2202.01.01");
  assert.equal(result.live_game_date, "2202.02.01");
  assert.equal(result.source, "save+live");
  assert.equal(result.data.counts.fleets, 2);
});

test("list and search are bounded, paginated, and parameterized", () => {
  const first = queryModule.executeStellarisSaveQuery(campaign, { action: "list", dataset: "fleets", source: "save", limit: 1 });
  assert.equal(first.data.length, 1);
  assert.equal(first.pagination.next_cursor, "v1:1");
  const second = queryModule.executeStellarisSaveQuery(campaign, { action: "search", dataset: "fleets", source: "save", query: "舰队' OR 1=1 --", limit: 20 });
  assert.deepEqual(second.data, []);
});

test("auto merges live mutable fleet fields while retaining save detail provenance", () => {
  const result = queryModule.executeStellarisSaveQuery(campaign, { action: "get", dataset: "fleets", source: "auto", id: "10" });
  assert.equal(result.source, "save+live");
  assert.equal(result.data[0].data.power, 240);
  assert.equal(result.data[0].data.ship_count, 3);
  assert.equal(result.data[0].field_sources.power, "live");
  assert.equal(result.data[0].field_sources.ship_count, "save");
});

test("compare uses the preceding retained index by default", () => {
  const result = queryModule.executeStellarisSaveQuery(campaign, { action: "compare", dataset: "fleets", source: "save" });
  assert.equal(result.compare_to_game_date, "2201.01.01");
  assert.equal(result.data.changed[0].id, "10");
  assert.equal(result.data.changed[0].fields.military_power.before, 100);
  assert.equal(result.data.changed[0].fields.military_power.after, 200);
});

test("live-only structural queries fail explicitly instead of falling back", () => {
  const result = queryModule.executeStellarisSaveQuery(campaign, { action: "list", dataset: "systems", source: "live" });
  assert.equal(result.status, "live_source_unavailable");
  assert.deepEqual(result.data, []);
});
