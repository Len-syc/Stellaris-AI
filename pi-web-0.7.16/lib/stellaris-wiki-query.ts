import {
  createReadStream,
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  renameSync,
  statSync,
  unlinkSync,
  watch,
  writeFileSync,
  type FSWatcher,
} from "node:fs";
import { createHash } from "node:crypto";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { defineTool } from "@earendil-works/pi-coding-agent";
import { Type, type Static } from "typebox";

const DEFAULT_WIKI_ROOT = "D:\\Stellari\\Wiki";
const DEFAULT_WIKI_BASE_URL = "https://qunxing.huijiwiki.com/wiki/";
const SCHEMA_VERSION = 1;
const DEFAULT_LIMIT = 10;
const MAX_LIMIT = 50;
const MAX_BYTES = 32 * 1024;
const MAX_PAGE_TEXT_BYTES = 16 * 1024 * 1024;
const SOURCE_STABILITY_DELAY_MS = 350;
const WATCH_DEBOUNCE_MS = 900;
const INCLUDED_NAMESPACES = new Set([0, 10, 828]);

const QuerySchema = Type.Object({
  action: Type.Union([
    Type.Literal("overview"),
    Type.Literal("search"),
    Type.Literal("list"),
    Type.Literal("get"),
  ]),
  query: Type.Optional(Type.String({ maxLength: 512 })),
  id: Type.Optional(Type.String({ maxLength: 128 })),
  namespace: Type.Optional(Type.Integer({ minimum: 0, maximum: 999 })),
  section: Type.Optional(Type.String({ maxLength: 256 })),
  limit: Type.Optional(Type.Integer({ minimum: 1, maximum: MAX_LIMIT })),
  cursor: Type.Optional(Type.String({ maxLength: 64 })),
}, { additionalProperties: false });

export type StellarisWikiQuery = Static<typeof QuerySchema>;

type JsonObject = Record<string, unknown>;

type WikiSource = {
  name: string;
  lengthBytes: number;
  modifiedAt: string;
  modifiedMs: number;
};

type WikiVersion = {
  fileName: string;
  fingerprint: string;
  parsedAt: string;
  sourceName: string;
  sourceLengthBytes: number;
  sourceModifiedAt: string;
  pages: number;
  chunks: number;
};

type WikiManifest = {
  schemaVersion: number;
  baseUrl: string;
  currentFile: string | null;
  current?: WikiVersion | null;
  previous?: WikiVersion | null;
};

type WikiStatus = {
  state: "missing" | "building" | "ready" | "failed";
  updatedAt: string;
  message?: string | null;
  current?: WikiVersion | null;
};

type WikiIndex = {
  root: string;
  databasePath: string;
  manifest: WikiManifest;
  status: WikiStatus;
};

type WikiPage = {
  pageId: string;
  title: string;
  namespace: number;
  revisionId: string;
  revisionTimestamp: string;
  rawText: string;
  redirectTitle: string | null;
};

type WikiChunk = {
  id: string;
  pageId: string;
  title: string;
  section: string;
  ordinal: number;
  text: string;
  searchText: string;
};

type XmlAttributes = Record<string, string>;

type ParsedXmlEvents = {
  onStart: (name: string, attributes: XmlAttributes, selfClosing: boolean) => void;
  onEnd: (name: string) => void;
  onText: (text: string) => void;
};

function isObject(value: unknown): value is JsonObject {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function readJson<T>(file: string): T | undefined {
  try {
    return JSON.parse(readFileSync(file, "utf8")) as T;
  } catch {
    return undefined;
  }
}

function writeJsonAtomically(file: string, value: unknown): void {
  const temporary = `${file}.${process.pid}.${Date.now()}.tmp`;
  writeFileSync(temporary, JSON.stringify(value, null, 2), { encoding: "utf8", flag: "wx" });
  renameSync(temporary, file);
}

function wikiRoot(): string {
  return path.resolve(process.env.STELLARIS_WIKI_PATH?.trim() || DEFAULT_WIKI_ROOT);
}

function wikiBaseUrl(): string {
  const configured = process.env.STELLARIS_WIKI_BASE_URL?.trim() || DEFAULT_WIKI_BASE_URL;
  return configured.endsWith("/") ? configured : `${configured}/`;
}

function sourceFiles(root: string): WikiSource[] {
  const sourceRoot = path.join(root, "source");
  if (!existsSync(sourceRoot)) return [];
  return readdirSync(sourceRoot)
    .filter((name) => name.toLocaleLowerCase().endsWith(".xml"))
    .map((name) => {
      const fullPath = path.join(sourceRoot, name);
      const stats = statSync(fullPath);
      return {
        name,
        lengthBytes: stats.size,
        modifiedAt: stats.mtime.toISOString(),
        modifiedMs: stats.mtimeMs,
      };
    })
    .filter((item) => statSync(path.join(sourceRoot, item.name)).isFile())
    .sort((left, right) => right.modifiedMs - left.modifiedMs || left.name.localeCompare(right.name));
}

function sourcePath(root: string, source: WikiSource): string {
  return path.join(root, "source", source.name);
}

function decodeEntities(value: string): string {
  const named: Record<string, string> = {
    amp: "&",
    apos: "'",
    gt: ">",
    lt: "<",
    quot: '"',
    nbsp: " ",
  };
  return value.replace(/&(#x[0-9a-f]+|#\d+|[a-z][a-z0-9]+);/gi, (full, entity: string) => {
    const lower = entity.toLocaleLowerCase();
    if (lower.startsWith("#x")) {
      const code = Number.parseInt(lower.slice(2), 16);
      return Number.isFinite(code) ? String.fromCodePoint(Math.min(code, 0x10ffff)) : full;
    }
    if (lower.startsWith("#")) {
      const code = Number.parseInt(lower.slice(1), 10);
      return Number.isFinite(code) ? String.fromCodePoint(Math.min(code, 0x10ffff)) : full;
    }
    return named[lower] ?? full;
  });
}

function localName(name: string): string {
  const separator = name.lastIndexOf(":");
  return (separator >= 0 ? name.slice(separator + 1) : name).toLocaleLowerCase();
}

function findTagEnd(value: string, start: number): number {
  let quote = "";
  for (let index = start; index < value.length; index++) {
    const character = value[index];
    if (quote) {
      if (character === quote) quote = "";
    } else if (character === '"' || character === "'") {
      quote = character;
    } else if (character === ">") {
      return index;
    }
  }
  return -1;
}

function parseTag(value: string): { name: string; attributes: XmlAttributes; closing: boolean; selfClosing: boolean } {
  const trimmed = value.trim();
  const closing = trimmed.startsWith("</");
  if (closing) {
    const match = /^<\/\s*([^\s>]+)\s*>$/.exec(trimmed);
    if (!match) throw new Error("Malformed XML closing tag.");
    return { name: localName(match[1]), attributes: {}, closing: true, selfClosing: false };
  }
  const body = trimmed.slice(1, trimmed.endsWith(">") ? -1 : undefined).trim();
  const selfClosing = /\/\s*$/.test(body);
  const withoutSlash = selfClosing ? body.replace(/\/\s*$/, "").trim() : body;
  const nameMatch = /^([^\s/>]+)/.exec(withoutSlash);
  if (!nameMatch) throw new Error("Malformed XML opening tag.");
  const attributes: XmlAttributes = {};
  const rest = withoutSlash.slice(nameMatch[0].length);
  const attributePattern = /([^\s=/>]+)\s*=\s*(?:"([^"]*)"|'([^']*)')/g;
  let match: RegExpExecArray | null;
  while ((match = attributePattern.exec(rest)) !== null) {
    attributes[localName(match[1])] = decodeEntities(match[2] ?? match[3] ?? "");
  }
  return { name: localName(nameMatch[1]), attributes, closing: false, selfClosing };
}

class StreamingXmlTokenizer {
  private buffer = "";
  private readonly events: ParsedXmlEvents;

  constructor(events: ParsedXmlEvents) {
    this.events = events;
  }

  feed(value: string): void {
    this.buffer += value;
    while (this.buffer.length > 0) {
      const open = this.buffer.indexOf("<");
      if (open < 0) {
        this.events.onText(this.buffer);
        this.buffer = "";
        return;
      }
      if (open > 0) {
        this.events.onText(this.buffer.slice(0, open));
        this.buffer = this.buffer.slice(open);
      }
      if (this.buffer.startsWith("<!--")) {
        const end = this.buffer.indexOf("-->", 4);
        if (end < 0) return;
        this.buffer = this.buffer.slice(end + 3);
        continue;
      }
      if (this.buffer.startsWith("<![CDATA[")) {
        const end = this.buffer.indexOf("]]>", 9);
        if (end < 0) return;
        this.events.onText(this.buffer.slice(9, end));
        this.buffer = this.buffer.slice(end + 3);
        continue;
      }
      if (this.buffer.startsWith("<?") || this.buffer.startsWith("<!")) {
        const end = findTagEnd(this.buffer, 2);
        if (end < 0) return;
        this.buffer = this.buffer.slice(end + 1);
        continue;
      }
      const end = findTagEnd(this.buffer, 1);
      if (end < 0) return;
      const token = this.buffer.slice(0, end + 1);
      this.buffer = this.buffer.slice(end + 1);
      const parsed = parseTag(token);
      if (parsed.closing) this.events.onEnd(parsed.name);
      else {
        this.events.onStart(parsed.name, parsed.attributes, parsed.selfClosing);
        if (parsed.selfClosing) this.events.onEnd(parsed.name);
      }
    }
  }

  finish(): void {
    if (this.buffer.trim()) throw new Error("Unexpected incomplete XML content at end of source.");
  }
}

class MediaWikiXmlReader {
  private readonly stack: string[] = [];
  private readonly onPage: (page: WikiPage) => void;
  private current: {
    title: string;
    namespace: string;
    pageId: string;
    revisionId: string;
    revisionTimestamp: string;
    rawText: string;
    redirectTitle: string | null;
    inRevision: boolean;
    capturedRevisionId: boolean;
    field: "title" | "namespace" | "pageId" | "revisionId" | "revisionTimestamp" | "rawText" | null;
    truncatedText: boolean;
  } | null = null;

  readonly tokenizer: StreamingXmlTokenizer;

  constructor(onPage: (page: WikiPage) => void) {
    this.onPage = onPage;
    this.tokenizer = new StreamingXmlTokenizer({
      onStart: (name, attributes) => this.start(name, attributes),
      onEnd: (name) => this.end(name),
      onText: (text) => this.text(text),
    });
  }

  private start(name: string, attributes: XmlAttributes): void {
    this.stack.push(name);
    if (name === "page") {
      if (this.current) throw new Error("Nested MediaWiki page element.");
      this.current = {
        title: "",
        namespace: "0",
        pageId: "",
        revisionId: "",
        revisionTimestamp: "",
        rawText: "",
        redirectTitle: null,
        inRevision: false,
        capturedRevisionId: false,
        field: null,
        truncatedText: false,
      };
      return;
    }
    if (!this.current) return;
    if (name === "revision") {
      this.current.inRevision = true;
      this.current.capturedRevisionId = false;
    } else if (name === "redirect") {
      this.current.redirectTitle = attributes.title ?? null;
    } else if (name === "title") {
      this.current.field = "title";
    } else if (name === "ns") {
      this.current.field = "namespace";
    } else if (name === "id" && !this.current.inRevision && !this.current.pageId) {
      this.current.field = "pageId";
    } else if (name === "id" && this.current.inRevision && !this.current.capturedRevisionId) {
      this.current.field = "revisionId";
      this.current.capturedRevisionId = true;
    } else if (name === "timestamp" && this.current.inRevision) {
      this.current.field = "revisionTimestamp";
    } else if (name === "text" && this.current.inRevision) {
      this.current.field = "rawText";
    }
  }

  private end(name: string): void {
    if (this.stack.at(-1) !== name) throw new Error(`Mismatched XML closing tag: ${name}.`);
    if (this.current?.field && this.stack.at(-1) === name) this.current.field = null;
    if (name === "revision" && this.current) this.current.inRevision = false;
    if (name === "page" && this.current) {
      const page = this.current;
      this.current = null;
      this.onPage({
        pageId: page.pageId.trim(),
        title: page.title.trim(),
        namespace: Number.parseInt(page.namespace.trim(), 10) || 0,
        revisionId: page.revisionId.trim(),
        revisionTimestamp: page.revisionTimestamp.trim(),
        rawText: page.rawText,
        redirectTitle: page.redirectTitle,
      });
    }
    this.stack.pop();
  }

  private text(value: string): void {
    const current = this.current;
    if (!current?.field) return;
    const decoded = decodeEntities(value);
    if (current.field === "rawText") {
      if (Buffer.byteLength(current.rawText, "utf8") >= MAX_PAGE_TEXT_BYTES) {
        current.truncatedText = true;
        return;
      }
      const remaining = MAX_PAGE_TEXT_BYTES - Buffer.byteLength(current.rawText, "utf8");
      current.rawText += decoded.slice(0, Math.max(0, remaining));
      if (Buffer.byteLength(decoded, "utf8") > remaining) current.truncatedText = true;
      return;
    }
    current[current.field] += decoded;
  }
}

function normalizeSearch(value: string): string {
  return value.toLocaleLowerCase().replace(/\s+/g, " ").trim();
}

function extractDependencies(rawText: string): string[] {
  const dependencies = new Set<string>();
  const templatePattern = /\{\{\s*([^{}|:#\s]+(?:\s+[^{}|:#]+)?)\s*(?:\||\}\})/g;
  let match: RegExpExecArray | null;
  while ((match = templatePattern.exec(rawText)) !== null) {
    const name = match[1].trim();
    if (name) dependencies.add(name.includes(":") ? name : `Template:${name}`);
  }
  const modulePattern = /\{\{\s*#invoke:\s*([^|}\s]+)/gi;
  while ((match = modulePattern.exec(rawText)) !== null) dependencies.add(`Module:${match[1].trim()}`);
  return [...dependencies].sort((left, right) => left.localeCompare(right));
}

function stripWikitext(rawText: string): string {
  let value = rawText
    .replace(/<!--[^]*?-->/g, "")
    .replace(/<ref(?:\s[^>]*)?>[^]*?<\/ref\s*>/gi, "")
    .replace(/<ref(?:\s[^>]*)?\s*\/\s*>/gi, "")
    .replace(/<br\s*\/?>/gi, "\n");
  for (let index = 0; index < 8; index++) {
    const next = value.replace(/\{\{[^{}]*\}\}/g, "");
    if (next === value) break;
    value = next;
  }
  value = value
    .replace(/\[\[([^\]|]+)\|([^\]]+)\]\]/g, "$2")
    .replace(/\[\[([^\]]+)\]\]/g, "$1")
    .replace(/\[https?:\/\/[^\s\]]+\s+([^\]]+)\]/g, "$1")
    .replace(/\[https?:\/\/[^\s\]]+\]/g, "")
    .replace(/^\s*[|!][^\n]*$/gm, "")
    .replace(/<[^>]+>/g, "")
    .replace(/'{2,5}/g, "")
    .replace(/[ \t]+/g, " ")
    .replace(/\n{3,}/g, "\n\n")
    .trim();
  return value;
}

function splitChunks(page: WikiPage, plainText: string): WikiChunk[] {
  const lines = plainText.split(/\r?\n/);
  const chunks: WikiChunk[] = [];
  let section = "概览";
  let buffer: string[] = [];
  let ordinal = 0;
  const flush = () => {
    const text = buffer.join("\n").replace(/\n{3,}/g, "\n\n").trim();
    buffer = [];
    if (!text) return;
    const id = `${page.pageId || page.title}#${ordinal}`;
    chunks.push({
      id,
      pageId: page.pageId || page.title,
      title: page.title,
      section,
      ordinal,
      text,
      searchText: normalizeSearch(`${page.title} ${section} ${text}`),
    });
    ordinal++;
  };
  for (const line of lines) {
    const heading = /^(={1,6})\s*(.*?)\s*\1\s*$/.exec(line);
    if (heading) {
      flush();
      section = heading[2].trim() || "概览";
    } else {
      buffer.push(line);
      if (buffer.join("\n").length > 6000) flush();
    }
  }
  flush();
  if (!chunks.length && page.redirectTitle) {
    const text = `重定向至：${page.redirectTitle}`;
    chunks.push({
      id: `${page.pageId || page.title}#0`,
      pageId: page.pageId || page.title,
      title: page.title,
      section: "重定向",
      ordinal: 0,
      text,
      searchText: normalizeSearch(`${page.title} 重定向 ${page.redirectTitle}`),
    });
  }
  return chunks;
}

function pageUrl(title: string, baseUrl: string): string {
  return `${baseUrl}${encodeURIComponent(title.replaceAll(" ", "_"))}`;
}

function isInside(parent: string, child: string): boolean {
  const relative = path.relative(path.resolve(parent), path.resolve(child));
  return relative.length > 0 && !relative.startsWith("..") && !path.isAbsolute(relative);
}

function parseCursor(cursor?: string): number {
  if (!cursor) return 0;
  const match = /^v1:(\d+)$/.exec(cursor);
  return match ? Math.min(Number(match[1]), 1_000_000) : 0;
}

function cursorFor(offset: number): string {
  return `v1:${offset}`;
}

function readManifest(root: string): WikiManifest | undefined {
  return readJson<WikiManifest>(path.join(root, "parsed", "index-manifest.json"));
}

function readStatus(root: string): WikiStatus {
  return readJson<WikiStatus>(path.join(root, "parsed", "index-status.json")) ?? {
    state: "missing",
    updatedAt: new Date().toISOString(),
    message: "Wiki index has not been built.",
  };
}

function openWikiIndex(root: string): WikiIndex | undefined {
  const manifest = readManifest(root);
  if (!manifest || manifest.schemaVersion !== SCHEMA_VERSION || !manifest.currentFile) return undefined;
  if (!/^[a-f0-9]{12}-schema1\.sqlite3$/i.test(manifest.currentFile)) return undefined;
  const indexes = path.join(root, "parsed", "indexes");
  const databasePath = path.resolve(indexes, manifest.currentFile);
  if (!isInside(indexes, databasePath) || !existsSync(databasePath)) return undefined;
  return { root, databasePath, manifest, status: readStatus(root) };
}

async function waitForStableSource(root: string, source: WikiSource): Promise<WikiSource> {
  const file = sourcePath(root, source);
  for (let attempt = 0; attempt < 8; attempt++) {
    const first = statSync(file);
    await new Promise((resolve) => setTimeout(resolve, SOURCE_STABILITY_DELAY_MS));
    const second = statSync(file);
    if (first.size === second.size && first.mtimeMs === second.mtimeMs) {
      return {
        name: source.name,
        lengthBytes: second.size,
        modifiedAt: second.mtime.toISOString(),
        modifiedMs: second.mtimeMs,
      };
    }
  }
  throw new Error("Wiki export is still being written; index build was deferred.");
}

function createIndexSchema(database: DatabaseSync): void {
  database.exec(`
    PRAGMA journal_mode=OFF;
    PRAGMA synchronous=OFF;
    CREATE TABLE metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);
    CREATE TABLE pages (
      page_id TEXT PRIMARY KEY,
      title TEXT NOT NULL,
      namespace INTEGER NOT NULL,
      revision_id TEXT NOT NULL,
      revision_timestamp TEXT NOT NULL,
      redirect_title TEXT,
      url TEXT NOT NULL,
      raw_text TEXT NOT NULL,
      plain_text TEXT NOT NULL,
      search_text TEXT NOT NULL,
      dependencies_json TEXT NOT NULL
    );
    CREATE TABLE chunks (
      id TEXT PRIMARY KEY,
      page_id TEXT NOT NULL,
      title TEXT NOT NULL,
      section TEXT NOT NULL,
      ordinal INTEGER NOT NULL,
      text TEXT NOT NULL,
      search_text TEXT NOT NULL,
      FOREIGN KEY(page_id) REFERENCES pages(page_id)
    );
    CREATE INDEX ix_pages_title ON pages(title COLLATE NOCASE);
    CREATE INDEX ix_pages_namespace ON pages(namespace, title COLLATE NOCASE);
    CREATE INDEX ix_chunks_page ON chunks(page_id, ordinal);
    CREATE INDEX ix_chunks_section ON chunks(section COLLATE NOCASE);
  `);
}

function insertMetadata(database: DatabaseSync, values: Record<string, string>): void {
  const statement = database.prepare("INSERT OR REPLACE INTO metadata(key,value) VALUES(?,?)");
  for (const [key, value] of Object.entries(values)) statement.run(key, value);
}

async function buildWikiIndex(root: string, requestedSource?: WikiSource): Promise<WikiIndex | undefined> {
  const source = await waitForStableSource(root, requestedSource ?? sourceFiles(root)[0]);
  const previous = openWikiIndex(root);
  const parsedRoot = path.join(root, "parsed");
  const indexesRoot = path.join(parsedRoot, "indexes");
  mkdirSync(indexesRoot, { recursive: true });
  const statusPath = path.join(parsedRoot, "index-status.json");
  const manifestPath = path.join(parsedRoot, "index-manifest.json");
  writeJsonAtomically(statusPath, {
    state: "building",
    updatedAt: new Date().toISOString(),
    message: "正在构建群星 Wiki 索引。",
    current: previous?.manifest.current ?? null,
  } satisfies WikiStatus);

  const temporary = path.join(indexesRoot, `.building-${process.pid}-${Date.now()}.sqlite3`);
  const database = new DatabaseSync(temporary);
  const hash = createHash("sha256");
  let pageCount = 0;
  let chunkCount = 0;
  try {
    createIndexSchema(database);
    const pageInsert = database.prepare(`
      INSERT INTO pages(page_id,title,namespace,revision_id,revision_timestamp,redirect_title,url,raw_text,plain_text,search_text,dependencies_json)
      VALUES(?,?,?,?,?,?,?,?,?,?,?)
    `);
    const chunkInsert = database.prepare(`
      INSERT INTO chunks(id,page_id,title,section,ordinal,text,search_text)
      VALUES(?,?,?,?,?,?,?)
    `);
    database.exec("BEGIN IMMEDIATE");
    const reader = new MediaWikiXmlReader((page) => {
      if (!page.title || !INCLUDED_NAMESPACES.has(page.namespace)) return;
      const pageId = page.pageId || createHash("sha256").update(page.title, "utf8").digest("hex").slice(0, 16);
      const plainText = stripWikitext(page.rawText);
      const dependencies = extractDependencies(page.rawText);
      const searchText = normalizeSearch(`${page.title} ${plainText} ${page.redirectTitle ?? ""}`);
      pageInsert.run(
        pageId,
        page.title,
        page.namespace,
        page.revisionId,
        page.revisionTimestamp,
        page.redirectTitle,
        pageUrl(page.title, wikiBaseUrl()),
        page.rawText,
        plainText,
        searchText,
        JSON.stringify(dependencies),
      );
      pageCount++;
      for (const chunk of splitChunks({ ...page, pageId }, plainText)) {
        chunkInsert.run(chunk.id, chunk.pageId, chunk.title, chunk.section, chunk.ordinal, chunk.text, chunk.searchText);
        chunkCount++;
      }
    });
    const decoder = new TextDecoder("utf-8");
    const stream = createReadStream(sourcePath(root, source));
    for await (const chunk of stream) {
      hash.update(chunk as Buffer);
      reader.tokenizer.feed(decoder.decode(chunk as Buffer, { stream: true }));
    }
    reader.tokenizer.feed(decoder.decode());
    reader.tokenizer.finish();
    database.exec("COMMIT");
    const fingerprint = hash.digest("hex");
    const parsedAt = new Date().toISOString();
    insertMetadata(database, {
      schema_version: String(SCHEMA_VERSION),
      fingerprint,
      parsed_at: parsedAt,
      source_name: source.name,
      source_length_bytes: String(source.lengthBytes),
      source_modified_at: source.modifiedAt,
      base_url: wikiBaseUrl(),
      page_count: String(pageCount),
      chunk_count: String(chunkCount),
    });
    database.close();
    const finalName = `${fingerprint.slice(0, 12)}-schema1.sqlite3`;
    const finalPath = path.join(indexesRoot, finalName);
    if (existsSync(finalPath)) unlinkSync(temporary);
    else renameSync(temporary, finalPath);
    const current: WikiVersion = {
      fileName: finalName,
      fingerprint,
      parsedAt,
      sourceName: source.name,
      sourceLengthBytes: source.lengthBytes,
      sourceModifiedAt: source.modifiedAt,
      pages: pageCount,
      chunks: chunkCount,
    };
    const manifest: WikiManifest = {
      schemaVersion: SCHEMA_VERSION,
      baseUrl: wikiBaseUrl(),
      currentFile: finalName,
      current,
      previous: previous?.manifest.current?.fingerprint === fingerprint ? previous.manifest.previous : previous?.manifest.current ?? null,
    };
    writeJsonAtomically(manifestPath, manifest);
    writeJsonAtomically(statusPath, { state: "ready", updatedAt: new Date().toISOString(), current } satisfies WikiStatus);
    const keepFiles = new Set<string>([finalName]);
    if (manifest.previous?.fileName) keepFiles.add(manifest.previous.fileName);
    const oldFiles: string[] = [];
    for (const file of [previous?.manifest.previous?.fileName, previous?.manifest.current?.fileName]) {
      if (file && !keepFiles.has(file)) oldFiles.push(file);
    }
    for (const file of oldFiles) {
      if (/^[a-f0-9]{12}-schema1\.sqlite3$/i.test(file)) {
        try { unlinkSync(path.join(indexesRoot, file)); } catch { /* old generated index may be in use */ }
      }
    }
    return openWikiIndex(root);
  } catch (error) {
    try { database.close(); } catch { /* ignore close failure */ }
    try { unlinkSync(temporary); } catch { /* ignore cleanup failure */ }
    writeJsonAtomically(statusPath, {
      state: "failed",
      updatedAt: new Date().toISOString(),
      message: error instanceof Error ? error.message : String(error),
      current: previous?.manifest.current ?? null,
    } satisfies WikiStatus);
    if (previous) return { ...previous, status: readStatus(root) };
    throw error;
  }
}

const buildPromises = new Map<string, Promise<WikiIndex | undefined>>();
const watchers = new Map<string, FSWatcher>();
const watchTimers = new Map<string, ReturnType<typeof setTimeout>>();

function startWatcher(root: string): void {
  if (watchers.has(root)) return;
  const sourceRoot = path.join(root, "source");
  mkdirSync(sourceRoot, { recursive: true });
  try {
    const watcher = watch(sourceRoot, () => {
      const existing = watchTimers.get(root);
      if (existing) clearTimeout(existing);
      const timer = setTimeout(() => {
        watchTimers.delete(root);
        const source = sourceFiles(root)[0];
        if (!source) return;
        const running = buildPromises.get(root);
        if (running) {
          const retry = setTimeout(() => {
            watchTimers.delete(root);
            const latest = sourceFiles(root)[0];
            if (!latest || buildPromises.has(root)) return;
            const promise = buildWikiIndex(root, latest)
              .catch((error) => { console.warn("[stellaris_wiki_query] background index build failed:", error); return undefined; })
              .finally(() => buildPromises.delete(root));
            buildPromises.set(root, promise);
          }, WATCH_DEBOUNCE_MS);
          watchTimers.set(root, retry);
          return;
        }
        const promise = buildWikiIndex(root, source)
          .catch((error) => { console.warn("[stellaris_wiki_query] background index build failed:", error); return undefined; })
          .finally(() => buildPromises.delete(root));
        buildPromises.set(root, promise);
      }, WATCH_DEBOUNCE_MS);
      watchTimers.set(root, timer);
    });
    watcher.on("error", () => watchers.delete(root));
    watchers.set(root, watcher);
  } catch {
    // A query remains usable without a watcher; the next query will re-check source metadata.
  }
}

async function ensureWikiIndex(root: string): Promise<WikiIndex | undefined> {
  startWatcher(root);
  const source = sourceFiles(root)[0];
  if (!source) return openWikiIndex(root);
  const current = openWikiIndex(root);
  const matches = current?.manifest.current &&
    current.manifest.current.sourceName === source.name &&
    current.manifest.current.sourceLengthBytes === source.lengthBytes &&
    current.manifest.current.sourceModifiedAt === source.modifiedAt;
  if (matches) return current;
  if (current) {
    if (!buildPromises.has(root)) {
      const promise = buildWikiIndex(root, source).finally(() => buildPromises.delete(root));
      buildPromises.set(root, promise);
    }
    return { ...current, status: { ...readStatus(root), state: "building" } };
  }
  const running = buildPromises.get(root);
  if (running) return running;
  const promise = buildWikiIndex(root, source).finally(() => buildPromises.delete(root));
  buildPromises.set(root, promise);
  return promise;
}

function rowValue(row: Record<string, unknown>, key: string): string | null {
  const value = row[key];
  return value === null || value === undefined ? null : String(value);
}

function makeSnippet(text: string, query: string): string {
  const lower = text.toLocaleLowerCase();
  const terms = query.split(/\s+/).filter(Boolean).map((term) => term.toLocaleLowerCase());
  const position = terms.reduce((best, term) => {
    const found = lower.indexOf(term);
    return found >= 0 && (best < 0 || found < best) ? found : best;
  }, -1);
  const start = Math.max(0, (position < 0 ? 0 : position) - 260);
  const end = Math.min(text.length, start + 900);
  return `${start > 0 ? "…" : ""}${text.slice(start, end).trim()}${end < text.length ? "…" : ""}`;
}

function pageResult(row: Record<string, unknown>): JsonObject {
  return {
    id: rowValue(row, "page_id"),
    title: rowValue(row, "title"),
    namespace: Number(row.namespace),
    revision_id: rowValue(row, "revision_id"),
    revision_timestamp: rowValue(row, "revision_timestamp"),
    redirect_title: rowValue(row, "redirect_title"),
    url: rowValue(row, "url"),
  };
}

function chunkResult(row: Record<string, unknown>, query?: string): JsonObject {
  return {
    id: rowValue(row, "id"),
    page_id: rowValue(row, "page_id"),
    title: rowValue(row, "title"),
    section: rowValue(row, "section"),
    ordinal: Number(row.ordinal),
    snippet: makeSnippet(String(row.text ?? ""), query ?? ""),
    url: rowValue(row, "url"),
    revision_id: rowValue(row, "revision_id"),
    revision_timestamp: rowValue(row, "revision_timestamp"),
  };
}

function boundedJson(result: Record<string, unknown>): string {
  let serialized = JSON.stringify(result);
  const data = Array.isArray(result.data) ? result.data as unknown[] : undefined;
  if (data?.length === 1 && isObject(data[0]) && Array.isArray(data[0].sections)) {
    const sections = data[0].sections as unknown[];
    while (Buffer.byteLength(serialized, "utf8") > MAX_BYTES && sections.length > 1) {
      sections.pop();
      result.truncated = true;
      serialized = JSON.stringify(result);
    }
  }
  while (Buffer.byteLength(serialized, "utf8") > MAX_BYTES && data && data.length > 1) {
    data.pop();
    result.truncated = true;
    serialized = JSON.stringify(result);
  }
  if (Buffer.byteLength(serialized, "utf8") <= MAX_BYTES) return serialized;
  return JSON.stringify({
    status: result.status,
    action: result.action,
    index_fingerprint: result.index_fingerprint,
    truncated: true,
    warnings: [...((result.warnings as unknown[]) ?? []), "Wiki query output exceeded 32 KiB; narrow the query or request a specific page."],
  });
}

function withBase(index: WikiIndex, action: StellarisWikiQuery["action"]): Record<string, unknown> {
  return {
    status: index.status.state === "failed" ? "ready_with_previous_index" : index.status.state,
    action,
    index_fingerprint: index.manifest.current?.fingerprint ?? null,
    indexed_at: index.manifest.current?.parsedAt ?? null,
    source: index.manifest.current ? {
      name: index.manifest.current.sourceName,
      revision_scope: "latest revision per page",
      base_url: index.manifest.baseUrl,
    } : null,
    warnings: index.status.message ? [index.status.message] : [],
  };
}

function queryIndex(index: WikiIndex, params: StellarisWikiQuery): Record<string, unknown> {
  const database = new DatabaseSync(index.databasePath, { readOnly: true });
  const offset = parseCursor(params.cursor);
  const limit = Math.min(MAX_LIMIT, params.limit ?? DEFAULT_LIMIT);
  try {
    if (params.action === "overview") {
      const pages = database.prepare("SELECT COUNT(*) AS count FROM pages").get() as { count: number };
      const chunks = database.prepare("SELECT COUNT(*) AS count FROM chunks").get() as { count: number };
      const namespaces = database.prepare("SELECT namespace,COUNT(*) AS count FROM pages GROUP BY namespace ORDER BY namespace").all() as Array<{ namespace: number; count: number }>;
      return {
        data: {
          page_count: Number(pages.count),
          chunk_count: Number(chunks.count),
          namespaces,
          included_namespaces: [...INCLUDED_NAMESPACES],
        },
        pagination: null,
      };
    }
    if (params.action === "get") {
      const page = database.prepare("SELECT * FROM pages WHERE page_id = ? LIMIT 1").get(params.id ?? "") as Record<string, unknown> | undefined;
      if (!page) return { status: "not_found", data: [], pagination: null, warnings: ["No Wiki page matched the requested id."] };
      const clauses = ["page_id = ?"];
      const values: Array<string | number> = [String(page.page_id)];
      if (params.section) { clauses.push("section = ?"); values.push(params.section); }
      values.push(limit, offset);
      const chunks = database.prepare(`SELECT c.id,c.page_id,p.title,c.section,c.ordinal,c.text,p.url,p.revision_id,p.revision_timestamp FROM chunks c JOIN pages p USING(page_id) WHERE ${clauses.join(" AND ")} ORDER BY c.ordinal LIMIT ? OFFSET ?`).all(...values) as Array<Record<string, unknown>>;
      let dependencies: unknown[] = [];
      try {
        const parsed = JSON.parse(String(page.dependencies_json ?? "[]")) as unknown;
        if (Array.isArray(parsed)) dependencies = parsed;
      } catch {
        dependencies = [];
      }
      return {
        data: [{ ...pageResult(page), dependencies, sections: chunks.map((row) => ({ section: rowValue(row, "section"), ordinal: Number(row.ordinal), text: String(row.text ?? ""), url: rowValue(row, "url"), revision_id: rowValue(row, "revision_id"), revision_timestamp: rowValue(row, "revision_timestamp") })) }],
        pagination: { limit, cursor: params.cursor ?? null, next_cursor: chunks.length === limit ? cursorFor(offset + chunks.length) : null },
      };
    }
    const clauses: string[] = [];
    const values: Array<string | number> = [];
    if (params.namespace !== undefined) { clauses.push("p.namespace = ?"); values.push(params.namespace); }
    if (params.section) { clauses.push("EXISTS (SELECT 1 FROM chunks c2 WHERE c2.page_id = p.page_id AND c2.section = ?)"); values.push(params.section); }
    if (params.action === "search") {
      const terms = normalizeSearch(params.query ?? "").split(" ").filter(Boolean);
      for (const term of terms) { clauses.push("instr(c.search_text, ?) > 0"); values.push(term); }
    }
    const where = clauses.length ? `WHERE ${clauses.join(" AND ")}` : "";
    if (params.action === "search") {
      values.push(limit + 1, offset);
      const rows = database.prepare(`SELECT c.id,c.page_id,c.title,c.section,c.ordinal,c.text,p.url,p.revision_id,p.revision_timestamp FROM chunks c JOIN pages p ON p.page_id = c.page_id ${where} ORDER BY p.title COLLATE NOCASE,c.ordinal LIMIT ? OFFSET ?`).all(...values) as Array<Record<string, unknown>>;
      const hasMore = rows.length > limit;
      if (hasMore) rows.pop();
      return { data: rows.map((row) => chunkResult(row, params.query)), pagination: { limit, cursor: params.cursor ?? null, next_cursor: hasMore ? cursorFor(offset + rows.length) : null } };
    }
    values.push(limit + 1, offset);
    const rows = database.prepare(`SELECT p.* FROM pages p ${where} ORDER BY p.title COLLATE NOCASE LIMIT ? OFFSET ?`).all(...values) as Array<Record<string, unknown>>;
    const hasMore = rows.length > limit;
    if (hasMore) rows.pop();
    return { data: rows.map(pageResult), pagination: { limit, cursor: params.cursor ?? null, next_cursor: hasMore ? cursorFor(offset + rows.length) : null } };
  } finally {
    database.close();
  }
}

export async function executeStellarisWikiQuery(params: StellarisWikiQuery): Promise<Record<string, unknown>> {
  const root = wikiRoot();
  let index: WikiIndex | undefined;
  try {
    index = await ensureWikiIndex(root);
  } catch (error) {
    const status = readStatus(root);
    return { status: status.state === "failed" ? "index_failed" : status.state, action: params.action, data: [], pagination: null, warnings: [status.message ?? (error instanceof Error ? error.message : String(error))] };
  }
  if (!index) return { status: "knowledge_missing", action: params.action, data: [], pagination: null, warnings: ["No MediaWiki XML export was found in the configured Wiki source directory."] };
  const base = withBase(index, params.action);
  if (params.action === "search" && !params.query?.trim()) return { ...base, status: "invalid_request", data: [], pagination: null, warnings: ["query is required for search."] };
  if (params.action === "get" && !params.id?.trim()) return { ...base, status: "invalid_request", data: [], pagination: null, warnings: ["id is required for get."] };
  try {
    return { ...base, ...queryIndex(index, params) };
  } catch (error) {
    return { ...base, status: "index_failed", data: [], pagination: null, warnings: [error instanceof Error ? error.message : String(error)] };
  }
}

export function createStellarisWikiQueryTool() {
  return defineTool({
    name: "stellaris_wiki_query",
    label: "Stellaris Wiki query",
    description: "Query the local indexed Stellaris Wiki. Use it for encyclopedic explanations and cite the returned page URL and revision time; use stellaris_save_query for current campaign facts and stellaris_knowledge_query for exact static game data.",
    promptSnippet: "Query indexed Stellaris Wiki excerpts with citations",
    promptGuidelines: [
      "Use stellaris_wiki_query instead of reading XML exports, SQLite indexes, HTML, or large Wiki files.",
      "Start broad questions with overview, search uncertain names, then use get with the exact page id.",
      "Paginate list/search results and include the returned Wiki title, URL, and revision timestamp in the answer.",
    ],
    parameters: QuerySchema,
    executionMode: "parallel" as const,
    async execute(_toolCallId, params, signal) {
      if (signal?.aborted) throw new Error("Stellaris Wiki query was aborted.");
      const result = await executeStellarisWikiQuery(params);
      return { content: [{ type: "text" as const, text: boundedJson(result) }], details: result };
    },
  });
}
