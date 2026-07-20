import {
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  renameSync,
  statSync,
  unlinkSync,
  writeFileSync,
} from "node:fs";
import { createHash } from "node:crypto";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { defineTool } from "@earendil-works/pi-coding-agent";
import { Type, type Static } from "typebox";

const DEFAULT_KNOWLEDGE_ROOT = "D:\\Stellari\\Wiki";
const SCHEMA_VERSION = 1;
const DEFAULT_LIMIT = 10;
const MAX_LIMIT = 50;
const MAX_BYTES = 32 * 1024;
const MAX_SEARCH_TEXT = 24_000;

const QuerySchema = Type.Object({
  action: Type.Union([
    Type.Literal("overview"),
    Type.Literal("search"),
    Type.Literal("list"),
    Type.Literal("get"),
  ]),
  query: Type.Optional(Type.String({ maxLength: 512 })),
  id: Type.Optional(Type.String({ maxLength: 512 })),
  dataset: Type.Optional(Type.String({ maxLength: 128, pattern: "^[A-Za-z0-9_.-]+$" })),
  source_file: Type.Optional(Type.String({ maxLength: 128, pattern: "^[^/\\\\]+\\.json$" })),
  kind: Type.Optional(Type.Union([
    Type.Literal("entity"),
    Type.Literal("topic"),
    Type.Literal("section"),
    Type.Literal("item"),
    Type.Literal("metadata"),
  ])),
  limit: Type.Optional(Type.Integer({ minimum: 1, maximum: MAX_LIMIT })),
  cursor: Type.Optional(Type.String({ maxLength: 64 })),
}, { additionalProperties: false });

export type StellarisKnowledgeQuery = Static<typeof QuerySchema>;

type JsonObject = Record<string, unknown>;

type SourceInfo = {
  name: string;
  lengthBytes: number;
  modifiedAt: string;
};

type KnowledgeManifest = {
  schemaVersion: number;
  signature: string;
  fingerprint: string;
  currentFile: string;
  builtAt: string;
  documents: number;
  sources: SourceInfo[];
};

type KnowledgeIndex = {
  root: string;
  databasePath: string;
  manifest: KnowledgeManifest;
  warning?: string;
};

type KnowledgeDocument = {
  id: string;
  sourceFile: string;
  dataset: string;
  kind: "entity" | "topic" | "section" | "item" | "metadata";
  name: string;
  documentPath: string;
  searchText: string;
  data: unknown;
};

function isObject(value: unknown): value is JsonObject {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function knowledgeRoot(): string {
  return path.resolve(process.env.STELLARIS_KNOWLEDGE_PATH?.trim() || DEFAULT_KNOWLEDGE_ROOT);
}

function readJson<T>(file: string): T | undefined {
  try {
    return JSON.parse(readFileSync(file, "utf8")) as T;
  } catch {
    return undefined;
  }
}

function sourceFiles(root: string): Array<SourceInfo & { fullPath: string; modifiedMs: number }> {
  if (!existsSync(root)) return [];
  return readdirSync(root)
    .filter((name) => name.toLocaleLowerCase().endsWith(".json"))
    .map((name) => {
      const fullPath = path.join(root, name);
      const stats = statSync(fullPath);
      return { name, fullPath, lengthBytes: stats.size, modifiedAt: stats.mtime.toISOString(), modifiedMs: stats.mtimeMs };
    })
    .filter((item) => statSync(item.fullPath).isFile())
    .sort((left, right) => left.name.localeCompare(right.name));
}

function sourceSignature(files: Array<SourceInfo & { modifiedMs: number }>): string {
  return createHash("sha256")
    .update(files.map((item) => `${item.name}|${item.lengthBytes}|${item.modifiedMs}`).join("\n"), "utf8")
    .digest("hex");
}

function safeSegment(value: string, fallback: string): string {
  const normalized = value.trim().replaceAll("/", "_").replaceAll("\\", "_").replaceAll("#", "_");
  return normalized || fallback;
}

function sourceAlias(fileName: string): string {
  if (fileName.toLocaleLowerCase() === "stellaris_game_data.json") return "game-data";
  if (fileName.toLocaleLowerCase() === "stellaris_unified_fixed.json") return "unified";
  return safeSegment(path.basename(fileName, path.extname(fileName)), "knowledge").toLocaleLowerCase();
}

function humanize(value: string): string {
  return value.replaceAll("_", " ").replaceAll("-", " ").replace(/\b\w/g, (character) => character.toLocaleUpperCase());
}

function searchableText(value: unknown, output: string[], depth = 0): void {
  if (output.join(" ").length >= MAX_SEARCH_TEXT || depth > 8 || value === null) return;
  if (typeof value === "string" || typeof value === "number" || typeof value === "boolean") {
    output.push(String(value));
    return;
  }
  if (Array.isArray(value)) {
    for (const item of value) searchableText(item, output, depth + 1);
    return;
  }
  if (isObject(value)) {
    for (const [key, item] of Object.entries(value)) {
      output.push(key);
      searchableText(item, output, depth + 1);
      if (output.join(" ").length >= MAX_SEARCH_TEXT) break;
    }
  }
}

function makeSearchText(document: Omit<KnowledgeDocument, "searchText">): string {
  const values = [document.id, document.dataset, document.name, document.documentPath];
  searchableText(document.data, values);
  return values.join(" ").slice(0, MAX_SEARCH_TEXT);
}

function shallowObject(value: JsonObject): JsonObject {
  const result: JsonObject = {};
  const sections: string[] = [];
  const itemCollections: Array<{ key: string; count: number }> = [];
  for (const [key, item] of Object.entries(value)) {
    if (isObject(item)) {
      sections.push(key);
    } else if (Array.isArray(item) && item.some((entry) => isObject(entry) || Array.isArray(entry))) {
      itemCollections.push({ key, count: item.length });
    } else {
      result[key] = item;
    }
  }
  if (sections.length) result._sections = sections;
  if (itemCollections.length) result._item_collections = itemCollections;
  return result;
}

function documentName(value: unknown, fallback: string): string {
  if (isObject(value)) {
    for (const key of ["name", "title", "id"]) {
      if (typeof value[key] === "string" && value[key].trim()) return value[key].trim();
    }
  }
  return humanize(fallback);
}

function addDocument(documents: KnowledgeDocument[], document: Omit<KnowledgeDocument, "searchText">): void {
  documents.push({ ...document, searchText: makeSearchText(document) });
}

function indexGameData(fileName: string, root: JsonObject, documents: KnowledgeDocument[]): void {
  const alias = sourceAlias(fileName);
  for (const [dataset, collection] of Object.entries(root)) {
    if (!isObject(collection)) {
      addDocument(documents, {
        id: `${alias}/${safeSegment(dataset, "data")}`,
        sourceFile: fileName,
        dataset,
        kind: dataset === "metadata" ? "metadata" : "entity",
        name: humanize(dataset),
        documentPath: dataset,
        data: collection,
      });
      continue;
    }
    if (dataset === "metadata") {
      addDocument(documents, {
        id: `${alias}/metadata`, sourceFile: fileName, dataset, kind: "metadata",
        name: "Game Data Metadata", documentPath: dataset, data: collection,
      });
      continue;
    }
    for (const [entryKey, value] of Object.entries(collection)) {
      addDocument(documents, {
        id: `${alias}/${safeSegment(dataset, "data")}/${safeSegment(entryKey, "entry")}`,
        sourceFile: fileName,
        dataset,
        kind: "entity",
        name: documentName(value, entryKey),
        documentPath: `${dataset}.${entryKey}`,
        data: value,
      });
    }
  }
}

function indexUnifiedValue(
  fileName: string,
  dataset: string,
  value: unknown,
  segments: string[],
  documents: KnowledgeDocument[],
  kind: KnowledgeDocument["kind"],
): void {
  const alias = sourceAlias(fileName);
  const finalSegment = segments.at(-1) || dataset;
  const id = [alias, ...segments.map((segment, index) => safeSegment(segment, `section-${index + 1}`))].join("/");
  const data = isObject(value) ? shallowObject(value) : value;
  addDocument(documents, {
    id,
    sourceFile: fileName,
    dataset,
    kind,
    name: documentName(value, finalSegment),
    documentPath: segments.join("."),
    data,
  });

  if (isObject(value)) {
    for (const [key, child] of Object.entries(value)) {
      if (isObject(child)) {
        indexUnifiedValue(fileName, dataset, child, [...segments, key], documents, "section");
      } else if (Array.isArray(child) && child.some((entry) => isObject(entry) || Array.isArray(entry))) {
        child.forEach((entry, index) => {
          const itemKey = isObject(entry) && (typeof entry.id === "string" || typeof entry.name === "string")
            ? String(entry.id ?? entry.name)
            : String(index + 1);
          indexUnifiedValue(fileName, dataset, entry, [...segments, key, itemKey], documents, "item");
        });
      }
    }
  } else if (Array.isArray(value)) {
    value.forEach((entry, index) => {
      const itemKey = isObject(entry) && (typeof entry.id === "string" || typeof entry.name === "string")
        ? String(entry.id ?? entry.name)
        : String(index + 1);
      indexUnifiedValue(fileName, dataset, entry, [...segments, itemKey], documents, "item");
    });
  }
}

function indexGenericData(fileName: string, root: unknown, documents: KnowledgeDocument[]): void {
  if (!isObject(root)) {
    indexUnifiedValue(fileName, "root", root, ["root"], documents, "topic");
    return;
  }
  for (const [dataset, value] of Object.entries(root)) {
    indexUnifiedValue(fileName, dataset, value, [dataset], documents, "topic");
  }
}

function buildDocuments(files: Array<SourceInfo & { fullPath: string }>): { documents: KnowledgeDocument[]; fingerprint: string } {
  const documents: KnowledgeDocument[] = [];
  const hash = createHash("sha256");
  for (const file of files) {
    const bytes = readFileSync(file.fullPath);
    hash.update(file.name, "utf8");
    hash.update(bytes);
    const parsed = JSON.parse(bytes.toString("utf8")) as unknown;
    if (file.name.toLocaleLowerCase() === "stellaris_game_data.json" && isObject(parsed)) {
      indexGameData(file.name, parsed, documents);
    } else {
      indexGenericData(file.name, parsed, documents);
    }
  }
  return { documents, fingerprint: hash.digest("hex") };
}

function writeManifest(file: string, manifest: KnowledgeManifest): void {
  const temporary = `${file}.${process.pid}.${Date.now()}.tmp`;
  writeFileSync(temporary, JSON.stringify(manifest, null, 2), { encoding: "utf8", flag: "wx" });
  renameSync(temporary, file);
}

function validManifest(root: string, manifest?: KnowledgeManifest): KnowledgeIndex | undefined {
  if (!manifest || manifest.schemaVersion !== SCHEMA_VERSION || !/^[a-f0-9]{12}-schema1\.sqlite3$/.test(manifest.currentFile)) return undefined;
  const indexes = path.join(root, "parsed", "indexes");
  const databasePath = path.resolve(indexes, manifest.currentFile);
  const relative = path.relative(indexes, databasePath);
  if (!relative || relative.startsWith("..") || path.isAbsolute(relative) || !existsSync(databasePath)) return undefined;
  return { root, databasePath, manifest };
}

export function ensureStellarisKnowledgeIndex(force = false): KnowledgeIndex | undefined {
  const root = knowledgeRoot();
  const files = sourceFiles(root);
  if (!files.length) return undefined;
  const parsed = path.join(root, "parsed");
  const indexes = path.join(parsed, "indexes");
  const manifestFile = path.join(parsed, "knowledge-index-manifest.json");
  const signature = sourceSignature(files);
  const previous = validManifest(root, readJson<KnowledgeManifest>(manifestFile));
  if (!force && previous?.manifest.signature === signature) return previous;

  mkdirSync(indexes, { recursive: true });
  let temporaryDatabase = path.join(indexes, `.building-${process.pid}-${Date.now()}.sqlite3`);
  try {
    const built = buildDocuments(files);
    const finalName = `${built.fingerprint.slice(0, 12)}-schema1.sqlite3`;
    const finalDatabase = path.join(indexes, finalName);
    const database = new DatabaseSync(temporaryDatabase);
    try {
      database.exec(`
        PRAGMA journal_mode=OFF;
        PRAGMA synchronous=OFF;
        CREATE TABLE documents (
          id TEXT PRIMARY KEY,
          source_file TEXT NOT NULL,
          dataset TEXT NOT NULL,
          kind TEXT NOT NULL,
          name TEXT NOT NULL,
          document_path TEXT NOT NULL,
          search_text TEXT NOT NULL,
          data_json TEXT NOT NULL
        );
        CREATE INDEX ix_documents_dataset ON documents(dataset, name);
        CREATE INDEX ix_documents_source ON documents(source_file, dataset);
        CREATE INDEX ix_documents_kind ON documents(kind, dataset);
      `);
      const insert = database.prepare(`
        INSERT INTO documents(id,source_file,dataset,kind,name,document_path,search_text,data_json)
        VALUES(?,?,?,?,?,?,?,?)
      `);
      database.exec("BEGIN IMMEDIATE");
      try {
        for (const document of built.documents) {
          insert.run(
            document.id, document.sourceFile, document.dataset, document.kind,
            document.name, document.documentPath, document.searchText, JSON.stringify(document.data),
          );
        }
        database.exec("COMMIT");
      } catch (error) {
        database.exec("ROLLBACK");
        throw error;
      }
    } finally {
      database.close();
    }
    if (existsSync(finalDatabase)) unlinkSync(temporaryDatabase);
    else renameSync(temporaryDatabase, finalDatabase);
    temporaryDatabase = "";
    const manifest: KnowledgeManifest = {
      schemaVersion: SCHEMA_VERSION,
      signature,
      fingerprint: built.fingerprint,
      currentFile: finalName,
      builtAt: new Date().toISOString(),
      documents: built.documents.length,
      sources: files.map(({ name, lengthBytes, modifiedAt }) => ({ name, lengthBytes, modifiedAt })),
    };
    writeManifest(manifestFile, manifest);
    return { root, databasePath: finalDatabase, manifest };
  } catch (error) {
    if (temporaryDatabase && existsSync(temporaryDatabase)) unlinkSync(temporaryDatabase);
    if (previous) return { ...previous, warning: `Knowledge index refresh failed; using the previous index: ${error instanceof Error ? error.message : String(error)}` };
    throw error;
  }
}

function parseCursor(cursor?: string): number {
  if (!cursor) return 0;
  const match = /^v1:(\d+)$/.exec(cursor);
  return match ? Math.min(Number(match[1]), 1_000_000) : 0;
}

function escapeLike(value: string): string {
  return value.replaceAll("\\", "\\\\").replaceAll("%", "\\%").replaceAll("_", "\\_");
}

function safeData(value: string): unknown {
  try { return JSON.parse(value) as unknown; }
  catch { return { parse_warning: "Indexed knowledge JSON is invalid." }; }
}

function compactValue(value: unknown, depth = 0): unknown {
  if (typeof value === "string") return value.length > 4_000 ? `${value.slice(0, 4_000)}…` : value;
  if (value === null || typeof value !== "object") return value;
  if (depth >= 5) return Array.isArray(value) ? `[${value.length} items]` : "[nested object]";
  if (Array.isArray(value)) {
    const items = value.slice(0, 30).map((item) => compactValue(item, depth + 1));
    if (value.length > items.length) items.push(`[${value.length - items.length} more items]`);
    return items;
  }
  return Object.fromEntries(Object.entries(value as JsonObject).slice(0, 60).map(([key, item]) => [key, compactValue(item, depth + 1)]));
}

function queryDocuments(index: KnowledgeIndex, params: StellarisKnowledgeQuery): { data: unknown[]; pagination: Record<string, unknown> } {
  const clauses: string[] = [];
  const values: Array<string | number> = [];
  if (params.id) { clauses.push("id = ?"); values.push(params.id); }
  if (params.dataset) { clauses.push("dataset = ?"); values.push(params.dataset); }
  if (params.source_file) { clauses.push("source_file = ?"); values.push(params.source_file); }
  if (params.kind) { clauses.push("kind = ?"); values.push(params.kind); }
  if (params.action === "search" && params.query?.trim()) {
    for (const term of params.query.trim().split(/\s+/u).slice(0, 8)) {
      clauses.push("LOWER(search_text) LIKE '%' || LOWER(?) || '%' ESCAPE '\\'");
      values.push(escapeLike(term));
    }
  }
  const offset = parseCursor(params.cursor);
  const limit = params.action === "get" ? 1 : Math.min(MAX_LIMIT, params.limit ?? DEFAULT_LIMIT);
  values.push(limit + 1, offset);
  const where = clauses.length ? `WHERE ${clauses.join(" AND ")}` : "";
  const database = new DatabaseSync(index.databasePath, { readOnly: true });
  try {
    const rows = database.prepare(`
      SELECT id,source_file,dataset,kind,name,document_path,data_json
      FROM documents ${where}
      ORDER BY CASE kind WHEN 'topic' THEN 0 WHEN 'entity' THEN 1 WHEN 'section' THEN 2 ELSE 3 END,
        name COLLATE NOCASE, id
      LIMIT ? OFFSET ?
    `).all(...values) as Array<Record<string, string>>;
    const hasMore = rows.length > limit;
    const pageRows = rows.slice(0, limit);
    return {
      data: pageRows.map((row) => ({
        id: row.id,
        source_file: row.source_file,
        dataset: row.dataset,
        kind: row.kind,
        name: row.name,
        path: row.document_path,
        data: compactValue(safeData(row.data_json)),
      })),
      pagination: {
        limit,
        returned: pageRows.length,
        next_cursor: hasMore ? `v1:${offset + pageRows.length}` : null,
      },
    };
  } finally {
    database.close();
  }
}

function overview(index: KnowledgeIndex): Record<string, unknown> {
  const database = new DatabaseSync(index.databasePath, { readOnly: true });
  try {
    const bySource = database.prepare("SELECT source_file, COUNT(*) AS count FROM documents GROUP BY source_file ORDER BY source_file").all();
    const byKind = database.prepare("SELECT kind, COUNT(*) AS count FROM documents GROUP BY kind ORDER BY kind").all();
    const datasets = database.prepare("SELECT dataset, COUNT(*) AS count FROM documents GROUP BY dataset ORDER BY dataset LIMIT 250").all();
    const metadataRow = database.prepare("SELECT data_json FROM documents WHERE kind='metadata' ORDER BY id LIMIT 1").get() as { data_json?: string } | undefined;
    return {
      game_data_metadata: metadataRow?.data_json ? safeData(metadataRow.data_json) : null,
      document_count: index.manifest.documents,
      by_source: bySource,
      by_kind: byKind,
      datasets,
    };
  } finally {
    database.close();
  }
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
  if (data?.length === 1 && isObject(data[0])) {
    const row = data[0] as JsonObject;
    row.data = { truncated: true, available_fields: isObject(row.data) ? Object.keys(row.data) : [], message: "Request a narrower section or search result." };
    result.truncated = true;
    text = JSON.stringify(result);
  }
  if (Buffer.byteLength(text, "utf8") <= MAX_BYTES) return text;
  return JSON.stringify({
    status: result.status,
    action: result.action,
    index_fingerprint: result.index_fingerprint,
    truncated: true,
    warnings: [...((result.warnings as unknown[]) ?? []), "Knowledge query output exceeded 32 KiB; narrow the dataset, ID, or search terms."],
  });
}

export function executeStellarisKnowledgeQuery(params: StellarisKnowledgeQuery): Record<string, unknown> {
  const warnings: string[] = [];
  let index: KnowledgeIndex | undefined;
  try {
    index = ensureStellarisKnowledgeIndex();
  } catch (error) {
    return { status: "index_failed", action: params.action, data: [], warnings: [error instanceof Error ? error.message : String(error)] };
  }
  if (!index) return {
    status: "knowledge_missing",
    action: params.action,
    message: "No JSON knowledge files were found in the configured Stellaris knowledge directory.",
    data: [],
    warnings,
  };
  if (index.warning) warnings.push(index.warning);
  const base: Record<string, unknown> = {
    status: index.warning ? "ready_with_previous_index" : "ready",
    action: params.action,
    index_fingerprint: index.manifest.fingerprint,
    indexed_at: index.manifest.builtAt,
    sources: index.manifest.sources,
    warnings,
  };
  if (params.action === "overview") return { ...base, data: overview(index), pagination: null };
  if (params.action === "search" && !params.query?.trim()) return { ...base, status: "invalid_request", message: "query is required for search.", data: [], pagination: null };
  if (params.action === "get" && !params.id?.trim()) return { ...base, status: "invalid_request", message: "id is required for get.", data: [], pagination: null };
  return { ...base, ...queryDocuments(index, params) };
}

export function createStellarisKnowledgeQueryTool() {
  return defineTool({
    name: "stellaris_knowledge_query",
    label: "Stellaris knowledge query",
    description: "Query a compact local index built from Stellaris JSON knowledge files. Use it for game rules, mechanics, technologies, buildings, components, traits, resources, and other static reference data; use stellaris_save_query for the current campaign state.",
    promptSnippet: "Query indexed Stellaris rules and reference data",
    promptGuidelines: [
      "Use stellaris_knowledge_query instead of reading the raw knowledge JSON files or generated SQLite index.",
      "Start broad mechanics questions with overview or search; use get with an exact returned ID; paginate lists.",
      "Do not treat static knowledge as evidence of the current campaign state. Use stellaris_save_query for current empires, fleets, planets, economy, diplomacy, and wars.",
    ],
    parameters: QuerySchema,
    executionMode: "parallel" as const,
    async execute(_toolCallId, params, signal) {
      if (signal?.aborted) throw new Error("Stellaris knowledge query was aborted.");
      const result = executeStellarisKnowledgeQuery(params);
      return { content: [{ type: "text" as const, text: boundedJson(result) }], details: result };
    },
  });
}
