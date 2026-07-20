import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { defineTool } from "@earendil-works/pi-coding-agent";
import { Type, type Static } from "typebox";

const ACTIONS = ["overview", "list", "get", "search", "compare"] as const;
const DATASETS = [
  "economy", "colonies", "planets", "fleets", "ships", "research", "diplomacy",
  "countries", "wars", "galaxy", "systems", "starbases", "leaders", "situations",
  "points_of_interest",
] as const;
const SOURCES = ["auto", "save", "live"] as const;
const LIVE_DATASETS = new Set<string>(["economy", "colonies", "planets", "fleets", "research", "diplomacy", "countries", "wars"]);
const MAX_BYTES = 32 * 1024;
const DEFAULT_LIMIT = 20;
const MAX_LIMIT = 100;

const QuerySchema = Type.Object({
  action: Type.Union([Type.Literal("overview"), Type.Literal("list"), Type.Literal("get"), Type.Literal("search"), Type.Literal("compare")]),
  dataset: Type.Union([
    Type.Literal("economy"), Type.Literal("colonies"), Type.Literal("planets"), Type.Literal("fleets"),
    Type.Literal("ships"), Type.Literal("research"), Type.Literal("diplomacy"), Type.Literal("countries"),
    Type.Literal("wars"), Type.Literal("galaxy"), Type.Literal("systems"), Type.Literal("starbases"),
    Type.Literal("leaders"), Type.Literal("situations"), Type.Literal("points_of_interest"),
  ]),
  source: Type.Optional(Type.Union([Type.Literal("auto"), Type.Literal("save"), Type.Literal("live")])),
  id: Type.Optional(Type.String({ maxLength: 256 })),
  query: Type.Optional(Type.String({ maxLength: 256 })),
  game_date: Type.Optional(Type.String({ maxLength: 32 })),
  compare_to: Type.Optional(Type.String({ maxLength: 32 })),
  filters: Type.Optional(Type.Object({
    owner_id: Type.Optional(Type.String({ maxLength: 128 })),
    system_id: Type.Optional(Type.String({ maxLength: 128 })),
    parent_id: Type.Optional(Type.String({ maxLength: 128 })),
    min_value: Type.Optional(Type.Number()),
    max_value: Type.Optional(Type.Number()),
    sort_by: Type.Optional(Type.Union([Type.Literal("name"), Type.Literal("id"), Type.Literal("sort_value")])),
    order: Type.Optional(Type.Union([Type.Literal("asc"), Type.Literal("desc")])),
  }, { additionalProperties: false })),
  limit: Type.Optional(Type.Integer({ minimum: 1, maximum: MAX_LIMIT })),
  cursor: Type.Optional(Type.String({ maxLength: 64 })),
}, { additionalProperties: false });

export type StellarisSaveQuery = Static<typeof QuerySchema>;

export function getStellarisSkillPaths(): string[] {
  return (process.env.STELLARIS_SKILLS_PATH ?? "")
    .split(path.delimiter)
    .map((value) => value.trim())
    .filter((value) => value.length > 0 && existsSync(value));
}

type IndexVersion = {
  fileName: string;
  gameDate: string;
  sourceFileName: string;
  fingerprint: string;
  parserVersion: string;
  parsedAt: string;
  lengthBytes: number;
};

type IndexManifest = {
  schemaVersion: number;
  parserVersion: string;
  currentFile?: string | null;
  versions: IndexVersion[];
};

type IndexStatus = {
  state?: string | number;
  message?: string | null;
  updatedAt?: string;
};

function indexStatusState(status?: IndexStatus): string | undefined {
  const state = status?.state;
  if (typeof state === "string") return state.toLowerCase();
  if (typeof state === "number") return ["missing", "building", "ready", "failed", "stale"][state];
  return undefined;
}

type QueryRow = {
  id: string;
  name: string;
  name_key: string | null;
  owner_id: string | null;
  parent_id: string | null;
  system_id: string | null;
  sort_value: number | null;
  data: Record<string, unknown>;
  field_sources: Record<string, "save" | "live">;
};

type LoadedIndex = {
  version: IndexVersion;
  databasePath: string;
  metadata: Record<string, string>;
};

type LiveSnapshot = {
  profile_id?: string;
  game_date?: string;
  created_at?: string;
  payload?: Record<string, unknown>;
};

function datasetKey(dataset: string): string {
  return dataset === "points_of_interest" ? "points-of-interest" : dataset;
}

function readJson<T>(file: string): T | undefined {
  try {
    return JSON.parse(readFileSync(file, "utf8")) as T;
  } catch {
    return undefined;
  }
}

function isInside(parent: string, child: string): boolean {
  const relative = path.relative(path.resolve(parent), path.resolve(child));
  return relative.length > 0 && !relative.startsWith("..") && !path.isAbsolute(relative);
}

function loadManifest(cwd: string): { parsed: string; manifest?: IndexManifest; status?: IndexStatus } {
  const parsed = path.join(path.resolve(cwd), "parsed");
  return {
    parsed,
    manifest: readJson<IndexManifest>(path.join(parsed, "index-manifest.json")),
    status: readJson<IndexStatus>(path.join(parsed, "index-status.json")),
  };
}

function selectVersion(manifest: IndexManifest, gameDate?: string): IndexVersion | undefined {
  if (gameDate) return manifest.versions.find((item) => item.gameDate === gameDate);
  return manifest.versions.find((item) => item.fileName === manifest.currentFile) ?? manifest.versions[0];
}

function openIndex(parsed: string, manifest: IndexManifest, gameDate?: string): LoadedIndex | undefined {
  const version = selectVersion(manifest, gameDate);
  if (!version || !/^[a-zA-Z0-9._-]+\.sqlite3$/.test(version.fileName)) return undefined;
  const indexes = path.join(parsed, "indexes");
  const databasePath = path.resolve(indexes, version.fileName);
  if (!isInside(indexes, databasePath) || !existsSync(databasePath)) return undefined;
  const database = new DatabaseSync(databasePath, { readOnly: true });
  try {
    const metadata = Object.fromEntries(
      (database.prepare("SELECT key, value FROM metadata").all() as Array<{ key: string; value: string }>)
        .map((item) => [item.key, item.value]),
    );
    return { version, databasePath, metadata };
  } finally {
    database.close();
  }
}

function parseCursor(cursor?: string): number {
  if (!cursor) return 0;
  const match = /^v1:(\d+)$/.exec(cursor);
  return match ? Math.min(Number(match[1]), 1_000_000) : 0;
}

function safeData(value: string): Record<string, unknown> {
  try {
    const parsed = JSON.parse(value) as unknown;
    return parsed && typeof parsed === "object" && !Array.isArray(parsed) ? parsed as Record<string, unknown> : { value: parsed };
  } catch {
    return { parse_warning: "Entity JSON in the index is invalid." };
  }
}

function saveRows(index: LoadedIndex, params: StellarisSaveQuery, fetchLimit?: number): QueryRow[] {
  const clauses = ["dataset = ?"];
  const values: Array<string | number> = [datasetKey(params.dataset)];
  if (params.id) { clauses.push("id = ?"); values.push(params.id); }
  if (params.action === "search" && params.query) {
    clauses.push("(name LIKE '%' || ? || '%' ESCAPE '\\' OR id LIKE '%' || ? || '%' ESCAPE '\\' OR COALESCE(name_key,'') LIKE '%' || ? || '%' ESCAPE '\\')");
    values.push(params.query, params.query, params.query);
  }
  if (params.filters?.owner_id) { clauses.push("owner_id = ?"); values.push(params.filters.owner_id); }
  if (params.filters?.system_id) { clauses.push("system_id = ?"); values.push(params.filters.system_id); }
  if (params.filters?.parent_id) { clauses.push("parent_id = ?"); values.push(params.filters.parent_id); }
  if (params.filters?.min_value !== undefined) { clauses.push("sort_value >= ?"); values.push(params.filters.min_value); }
  if (params.filters?.max_value !== undefined) { clauses.push("sort_value <= ?"); values.push(params.filters.max_value); }
  const sort = params.filters?.sort_by ?? "sort_value";
  const order = params.filters?.order ?? (sort === "sort_value" ? "desc" : "asc");
  const limit = fetchLimit ?? Math.min(MAX_LIMIT, params.limit ?? DEFAULT_LIMIT);
  const offset = fetchLimit ? 0 : parseCursor(params.cursor);
  values.push(limit, offset);
  const sql = `SELECT id,name,name_key,owner_id,parent_id,system_id,sort_value,data_json
    FROM entities WHERE ${clauses.join(" AND ")}
    ORDER BY ${sort === "name" ? "name COLLATE NOCASE" : sort} ${order === "desc" ? "DESC" : "ASC"}, id ASC
    LIMIT ? OFFSET ?`;
  const database = new DatabaseSync(index.databasePath, { readOnly: true });
  try {
    return (database.prepare(sql).all(...values) as Array<Record<string, string | number | null>>).map((row) => {
      const data = safeData(String(row.data_json));
      return {
        id: String(row.id),
        name: String(row.name),
        name_key: row.name_key === null ? null : String(row.name_key),
        owner_id: row.owner_id === null ? null : String(row.owner_id),
        parent_id: row.parent_id === null ? null : String(row.parent_id),
        system_id: row.system_id === null ? null : String(row.system_id),
        sort_value: row.sort_value === null ? null : Number(row.sort_value),
        data,
        field_sources: Object.fromEntries(Object.keys(data).map((key) => [key, "save" as const])),
      };
    });
  } finally {
    database.close();
  }
}

function latestLiveSnapshot(cwd: string): LiveSnapshot | undefined {
  const directory = path.join(path.resolve(cwd), "snapshots");
  if (!existsSync(directory)) return undefined;
  const latest = readdirSync(directory)
    .filter((name) => /^snapshot-.*\.json$/i.test(name))
    .map((name) => path.join(directory, name))
    .filter((file) => statSync(file).isFile())
    .sort((left, right) => statSync(right).mtimeMs - statSync(left).mtimeMs)[0];
  return latest ? readJson<LiveSnapshot>(latest) : undefined;
}

function compareGameDate(left?: string, right?: string): number {
  const parts = (value?: string) => (value ?? "").split(".").map((part) => Number(part) || 0);
  const a = parts(left); const b = parts(right);
  for (let index = 0; index < Math.max(a.length, b.length); index++) {
    if ((a[index] ?? 0) !== (b[index] ?? 0)) return (a[index] ?? 0) - (b[index] ?? 0);
  }
  return 0;
}

function campaignMatches(cwd: string, index: LoadedIndex, live: LiveSnapshot): { valid: boolean; warning?: string } {
  const profileId = path.basename(path.resolve(cwd));
  if (!live.profile_id || live.profile_id.toLowerCase() !== profileId.toLowerCase() || index.metadata.profile_id?.toLowerCase() !== profileId.toLowerCase())
    return { valid: false, warning: "Live snapshot and save index are bound to different save profiles." };
  if (compareGameDate(live.game_date ?? String(live.payload?.date ?? ""), index.version.gameDate) < 0)
    return { valid: false, warning: "Live snapshot is older than the selected save index." };
  const saveCampaign = index.metadata.campaign_id;
  const liveCampaign = String(live.payload?.campaign_id ?? "");
  const confirmed = readJson<{ campaignId?: string; campaign_id?: string }>(path.join(cwd, "campaign-binding.json"));
  const boundCampaign = confirmed?.campaignId ?? confirmed?.campaign_id ?? "";
  if (saveCampaign && liveCampaign && saveCampaign === liveCampaign) return { valid: true };
  if (boundCampaign && liveCampaign === boundCampaign && (!saveCampaign || saveCampaign === boundCampaign)) return { valid: true };
  return { valid: false, warning: "Campaign identity is not consistently confirmed; save and live data were not mixed." };
}

function rowFromLive(id: string, name: string, data: Record<string, unknown>, sortValue?: number | null): QueryRow {
  return {
    id, name: name || id, name_key: null,
    owner_id: typeof data.owner_id === "string" ? data.owner_id : null,
    parent_id: typeof data.parent_id === "string" ? data.parent_id : null,
    system_id: typeof data.system_id === "string" ? data.system_id : null,
    sort_value: sortValue ?? null,
    data,
    field_sources: Object.fromEntries(Object.keys(data).map((key) => [key, "live" as const])),
  };
}

function liveRows(dataset: string, live: LiveSnapshot, index: LoadedIndex): QueryRow[] {
  const payload = live.payload ?? {};
  const playerId = index.metadata.player_country_id || "player";
  if (dataset === "economy" && payload.economy && typeof payload.economy === "object")
    return [rowFromLive(playerId, String((payload.empire_identity as Record<string, unknown> | undefined)?.name ?? playerId), payload.economy as Record<string, unknown>)];
  if (dataset === "countries" && payload.empire_identity && typeof payload.empire_identity === "object")
    return [rowFromLive(playerId, String((payload.empire_identity as Record<string, unknown>).name ?? playerId), { ...(payload.empire_identity as Record<string, unknown>), is_player: true })];
  if (dataset === "research" && payload.research && typeof payload.research === "object") {
    const research = payload.research as Record<string, unknown>;
    return Object.entries(research).map(([category, value]) => rowFromLive(category, category, { category, ...(value as Record<string, unknown>) }, Number((value as Record<string, unknown>)?.monthly ?? 0)));
  }
  const key = dataset === "colonies" ? "planets" : dataset;
  const values = payload[key];
  if (!Array.isArray(values)) return [];
  return values.filter((value) => value && typeof value === "object").map((value, indexValue) => {
    const data = value as Record<string, unknown>;
    const id = String(data.id ?? data.planet_uid ?? data.fleet_uid ?? data.country_uid ?? `${dataset}-${indexValue + 1}`);
    const normalised = { ...data };
    if (typeof data.system_uid === "string") normalised.system_id = data.system_uid;
    const sortValue = Number(data.power ?? data.population ?? data.stability ?? 0);
    return rowFromLive(id, String(data.name ?? id), normalised, Number.isFinite(sortValue) ? sortValue : null);
  });
}

function mergeRows(saved: QueryRow[], live: QueryRow[]): QueryRow[] {
  const remaining = new Map(live.map((row) => [row.id, row]));
  const byName = new Map(live.map((row) => [row.name.toLocaleLowerCase(), row]));
  const result = saved.map((row) => {
    const update = remaining.get(row.id) ?? byName.get(row.name.toLocaleLowerCase());
    if (!update) return row;
    remaining.delete(update.id);
    return {
      ...row,
      name: update.name || row.name,
      owner_id: update.owner_id ?? row.owner_id,
      parent_id: update.parent_id ?? row.parent_id,
      system_id: update.system_id ?? row.system_id,
      sort_value: update.sort_value ?? row.sort_value,
      data: { ...row.data, ...update.data },
      field_sources: { ...row.field_sources, ...update.field_sources },
    };
  });
  return result.concat([...remaining.values()]);
}

function filterRows(rows: QueryRow[], params: StellarisSaveQuery): QueryRow[] {
  let result = rows;
  if (params.id) result = result.filter((row) => row.id === params.id);
  if (params.action === "search" && params.query) {
    const query = params.query.toLocaleLowerCase();
    result = result.filter((row) => row.id.toLocaleLowerCase().includes(query) || row.name.toLocaleLowerCase().includes(query) || row.name_key?.toLocaleLowerCase().includes(query));
  }
  if (params.filters?.owner_id) result = result.filter((row) => row.owner_id === params.filters?.owner_id || row.data.owner_id === params.filters?.owner_id);
  if (params.filters?.system_id) result = result.filter((row) => row.system_id === params.filters?.system_id || row.data.system_id === params.filters?.system_id);
  if (params.filters?.parent_id) result = result.filter((row) => row.parent_id === params.filters?.parent_id || row.data.parent_id === params.filters?.parent_id);
  if (params.filters?.min_value !== undefined) result = result.filter((row) => row.sort_value !== null && row.sort_value >= params.filters!.min_value!);
  if (params.filters?.max_value !== undefined) result = result.filter((row) => row.sort_value !== null && row.sort_value <= params.filters!.max_value!);
  const sort = params.filters?.sort_by ?? "sort_value";
  const direction = (params.filters?.order ?? (sort === "sort_value" ? "desc" : "asc")) === "desc" ? -1 : 1;
  return result.sort((left, right) => {
    const a = sort === "name" ? left.name : sort === "id" ? left.id : left.sort_value ?? Number.NEGATIVE_INFINITY;
    const b = sort === "name" ? right.name : sort === "id" ? right.id : right.sort_value ?? Number.NEGATIVE_INFINITY;
    return (typeof a === "number" && typeof b === "number" ? a - b : String(a).localeCompare(String(b))) * direction;
  });
}

function paginate(rows: QueryRow[], params: StellarisSaveQuery): { data: QueryRow[]; pagination: Record<string, unknown> } {
  const offset = parseCursor(params.cursor);
  const limit = Math.min(MAX_LIMIT, params.limit ?? DEFAULT_LIMIT);
  const data = rows.slice(offset, offset + limit);
  const next = offset + data.length < rows.length ? `v1:${offset + data.length}` : null;
  return { data, pagination: { limit, returned: data.length, next_cursor: next } };
}

function overview(index: LoadedIndex): Record<string, unknown> {
  const database = new DatabaseSync(index.databasePath, { readOnly: true });
  try {
    const counts = Object.fromEntries((database.prepare("SELECT dataset, COUNT(*) AS count FROM entities GROUP BY dataset ORDER BY dataset").all() as Array<{ dataset: string; count: number }>).map((row) => [row.dataset.replaceAll("-", "_"), row.count]));
    const playerEconomy = database.prepare("SELECT data_json FROM entities WHERE dataset='economy' AND id=? LIMIT 1").get(index.metadata.player_country_id ?? "") as { data_json?: string } | undefined;
    return {
      game_version: index.metadata.game_version,
      campaign_id: index.metadata.campaign_id || null,
      player_country_id: index.metadata.player_country_id || null,
      counts,
      player_economy: playerEconomy?.data_json ? safeData(playerEconomy.data_json) : null,
    };
  } finally {
    database.close();
  }
}

function compareRows(current: QueryRow[], previous: QueryRow[]): Record<string, unknown> {
  const before = new Map(previous.map((row) => [row.id, row]));
  const after = new Map(current.map((row) => [row.id, row]));
  const added = current.filter((row) => !before.has(row.id)).map((row) => ({ id: row.id, name: row.name }));
  const removed = previous.filter((row) => !after.has(row.id)).map((row) => ({ id: row.id, name: row.name }));
  const changed: Array<Record<string, unknown>> = [];
  for (const row of current) {
    const old = before.get(row.id);
    if (!old) continue;
    const fieldChanges: Record<string, { before: unknown; after: unknown }> = {};
    for (const key of new Set([...Object.keys(old.data), ...Object.keys(row.data)])) {
      if (JSON.stringify(old.data[key]) !== JSON.stringify(row.data[key])) fieldChanges[key] = { before: old.data[key], after: row.data[key] };
      if (Object.keys(fieldChanges).length >= 50) break;
    }
    if (Object.keys(fieldChanges).length) changed.push({ id: row.id, name: row.name, fields: fieldChanges });
  }
  return { added, removed, changed };
}

function boundedJson(result: Record<string, unknown>): string {
  let text = JSON.stringify(result);
  const data = Array.isArray(result.data) ? result.data as unknown[] : undefined;
  while (Buffer.byteLength(text, "utf8") > MAX_BYTES && data && data.length > 1) {
    data.pop();
    result.truncated = true;
    text = JSON.stringify(result);
  }
  if (Buffer.byteLength(text, "utf8") <= MAX_BYTES) return text;
  const compact = {
    status: result.status,
    index: result.index,
    save_file: result.save_file,
    save_game_date: result.save_game_date,
    live_game_date: result.live_game_date,
    source: result.source,
    truncated: true,
    warnings: [...((result.warnings as unknown[]) ?? []), "A single result exceeded the 32 KiB tool output limit; request a narrower entity or dataset."],
    pagination: result.pagination,
  };
  return JSON.stringify(compact).slice(0, MAX_BYTES);
}

export function executeStellarisSaveQuery(cwd: string, params: StellarisSaveQuery): Record<string, unknown> {
  const source = params.source ?? "auto";
  const warnings: string[] = [];
  const loaded = loadManifest(cwd);
  const statusState = indexStatusState(loaded.status);
  if (!loaded.manifest?.versions?.length) return {
    status: statusState === "building" ? "building" : "index_missing",
    message: loaded.status?.message ?? "No indexed Stellaris save is available for this campaign.",
    data: [], warnings,
  };
  const index = openIndex(loaded.parsed, loaded.manifest, params.game_date);
  if (!index) return { status: "index_version_missing", requested_game_date: params.game_date ?? null, data: [], warnings };
  const live = latestLiveSnapshot(cwd);
  const match = live ? campaignMatches(cwd, index, live) : { valid: false, warning: "No live snapshot is available." };
  if (match.warning) warnings.push(match.warning);
  const liveSupported = LIVE_DATASETS.has(params.dataset);
  let actualSource: "save" | "live" | "save+live" = "save";

  const base: Record<string, unknown> = {
    status: statusState === "failed"
      ? "ready_with_previous_index"
      : statusState === "building" ? "building_with_previous_index" : "ready",
    index: index.version.fileName,
    parser_version: index.version.parserVersion,
    save_file: index.version.sourceFileName,
    save_game_date: index.version.gameDate,
    live_game_date: live?.game_date ?? live?.payload?.date ?? null,
    dataset: params.dataset,
    requested_source: source,
    warnings,
  };

  if (params.action === "overview") {
    const data = overview(index);
    if (source !== "save" && live && match.valid) {
      data.live_summary = live.payload;
      actualSource = "save+live";
    }
    return { ...base, source: actualSource, domain_sources: { structural: "save", mutable: actualSource }, data, pagination: null };
  }

  if (source === "live" && (!live || !match.valid || !liveSupported)) {
    if (!liveSupported) warnings.push(`Dataset '${params.dataset}' has no live projection; use source='save' or 'auto'.`);
    return { ...base, status: "live_source_unavailable", source: "live", data: [], pagination: { limit: params.limit ?? DEFAULT_LIMIT, returned: 0, next_cursor: null } };
  }

  if (params.action === "compare") {
    const currentRows = saveRows(index, { ...params, action: "list", cursor: undefined }, 1000);
    const candidates = loaded.manifest.versions.filter((item) => item.fileName !== index.version.fileName);
    const compareVersion = params.compare_to
      ? loaded.manifest.versions.find((item) => item.gameDate === params.compare_to)
      : candidates[0];
    const previousIndex = compareVersion ? openIndex(loaded.parsed, { ...loaded.manifest, currentFile: compareVersion.fileName }) : undefined;
    if (!previousIndex) return { ...base, status: "compare_version_missing", source: "save", data: null, pagination: null };
    const previousRows = saveRows(previousIndex, { ...params, action: "list", cursor: undefined }, 1000);
    return {
      ...base, source: "save", compare_to_index: previousIndex.version.fileName,
      compare_to_game_date: previousIndex.version.gameDate, data: compareRows(currentRows, previousRows), pagination: null,
    };
  }

  let rows: QueryRow[];
  if (source === "live") {
    rows = filterRows(liveRows(params.dataset, live!, index), params);
    actualSource = "live";
  } else if (source === "auto" && live && match.valid && liveSupported) {
    rows = filterRows(mergeRows(saveRows(index, { ...params, id: undefined, query: undefined, cursor: undefined }, 1000), liveRows(params.dataset, live, index)), params);
    actualSource = "save+live";
  } else {
    rows = saveRows(index, { ...params, cursor: undefined }, 1000);
  }
  const page = paginate(rows, params);
  return { ...base, source: actualSource, domain_sources: { entity_details: "save", mutable_fields: actualSource }, ...page };
}

export function createStellarisSaveQueryTool(cwd: string) {
  return defineTool({
    name: "stellaris_save_query",
    label: "Stellaris save query",
    description: "Query the active campaign's compact, versioned Stellaris save index. Supports overview, bounded lists, entity lookup, name search, and save-to-save comparison without exposing raw saves, SQLite paths, or large JSON files.",
    promptSnippet: "Query indexed Stellaris campaign data",
    promptGuidelines: [
      "Use stellaris_save_query instead of reading .sav, SQLite, parsed JSON, or snapshot files directly.",
      "Start broad campaign questions with action=overview; search before get when an entity name is uncertain; paginate lists; use compare for changes.",
    ],
    parameters: QuerySchema,
    executionMode: "parallel" as const,
    async execute(_toolCallId, params, signal) {
      if (signal?.aborted) throw new Error("Stellaris save query was aborted.");
      const result = executeStellarisSaveQuery(cwd, params);
      return { content: [{ type: "text" as const, text: boundedJson(result) }], details: result };
    },
  });
}
