import assert from "node:assert/strict";
import {
  existsSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import test, { after } from "node:test";
import { SessionManager } from "@earendil-works/pi-coding-agent";
import { NextRequest } from "next/server.js";
import { createJiti } from "jiti";

const root = mkdtempSync(join(tmpdir(), "stellaris-pi-web-"));
process.env.PI_CODING_AGENT_DIR = join(root, "agent");
const jiti = createJiti(import.meta.url);
const contextModule = await jiti.import("./stellaris-context.ts");
const promptModule = await jiti.import("./stellaris-prompt.ts");
const sessionReader = await jiti.import("./session-reader.ts");
const { proxy } = await jiti.import("../proxy.ts");

after(() => {
  contextModule.setStellarisContext(null);
  rmSync(root, { recursive: true, force: true });
});

function persistConversation(session, userText) {
  session.appendMessage({ role: "user", content: userText, timestamp: Date.now() });
  session.appendMessage({
    role: "assistant",
    content: [{ type: "text", text: "ok" }],
    api: "openai-completions",
    provider: "test",
    model: "test",
    usage: {
      input: 1,
      output: 1,
      cacheRead: 0,
      cacheWrite: 0,
      totalTokens: 2,
      cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0 },
    },
    stopReason: "stop",
    timestamp: Date.now(),
  });
}

test("loopback requests require the per-process token for pages, assets, and APIs", async () => {
  process.env.STELLARIS_SESSION_TOKEN = "test-session-token";
  for (const path of ["/", "/_next/static/app.js", "/api/stellaris/health"]) {
    const unauthorized = proxy(new NextRequest(`http://127.0.0.1:32123${path}`));
    assert.equal(unauthorized.status, 401);

    const authorized = proxy(new NextRequest(`http://127.0.0.1:32123${path}`, {
      headers: { "X-Stellaris-Token": "test-session-token" },
    }));
    assert.equal(authorized.status, 200);
    assert.equal(authorized.headers.get("cache-control"), "private, no-store");
  }
});

test("context is absolute, creates per-save session storage, and rejects relative paths", () => {
  const archive = join(root, "archive", "campaign-alpha");
  const context = contextModule.setStellarisContext({
    v: 1,
    revision: 7,
    displayName: "campaign-alpha",
    archiveDirectory: archive,
  });

  assert.equal(context.archiveDirectory, resolve(archive));
  assert.equal(context.revision, 7);
  assert.equal(contextModule.getStellarisContextRevision(), 7);
  assert.equal(context.sessionsDirectory, join(resolve(archive), ".pi", "sessions"));
  assert.ok(existsSync(context.sessionsDirectory));
  assert.equal(contextModule.samePath(archive, resolve(archive)), true);
  assert.equal(contextModule.isPathInside(join(context.sessionsDirectory, "a.jsonl"), context.sessionsDirectory), true);
  assert.equal(contextModule.isPathInside(join(root, "outside.jsonl"), context.sessionsDirectory), false);
  assert.throws(
    () => contextModule.setStellarisContext({ v: 1, displayName: "bad", archiveDirectory: "relative" }),
    /absolute archiveDirectory/,
  );
  contextModule.setStellarisContext(null, 8);
  assert.equal(contextModule.getStellarisContextRevision(), 8);
});

test("session discovery is isolated to the active save and survives a cache reset", async () => {
  const alpha = join(root, "archive", "campaign-alpha");
  const beta = join(root, "archive", "campaign-beta");
  const alphaContext = contextModule.setStellarisContext({
    v: 1,
    displayName: "campaign-alpha",
    archiveDirectory: alpha,
  });
  const alphaSession = SessionManager.create(alpha, alphaContext.sessionsDirectory);
  persistConversation(alphaSession, "alpha");
  alphaSession.appendSessionInfo("alpha conversation");

  const betaContext = contextModule.setStellarisContext({
    v: 1,
    displayName: "campaign-beta",
    archiveDirectory: beta,
  });
  const betaSession = SessionManager.create(beta, betaContext.sessionsDirectory);
  persistConversation(betaSession, "beta");
  betaSession.appendSessionInfo("beta conversation");

  sessionReader.invalidateSessionListCache();
  const betaSessions = await sessionReader.listAllSessions();
  assert.deepEqual(betaSessions.map((session) => session.name), ["beta conversation"]);

  contextModule.setStellarisContext({
    v: 1,
    displayName: "campaign-alpha",
    archiveDirectory: alpha,
  });
  sessionReader.invalidateSessionListCache();
  const restoredAlphaSessions = await sessionReader.listAllSessions();
  assert.deepEqual(restoredAlphaSessions.map((session) => session.name), ["alpha conversation"]);
  assert.ok(readdirSync(alphaContext.sessionsDirectory).some((name) => name.endsWith(".jsonl")));
});

test("the shared advisor prompt has a default and updates atomically", () => {
  const initial = promptModule.readStellarisPrompt();
  assert.match(initial, /当前《群星》战役/);
  assert.match(initial, /stellaris_save_query/);
  assert.match(initial, /我方帝国身份/);
  assert.match(initial, /归属未知/);

  const updated = promptModule.writeStellarisPrompt("新的全局顾问提示词");
  assert.equal(updated, "新的全局顾问提示词");
  assert.equal(promptModule.readStellarisPrompt(), updated);
  assert.equal(readFileSync(promptModule.getStellarisPromptPath(), "utf8"), updated);
  assert.equal(
    readdirSync(process.env.PI_CODING_AGENT_DIR).some((name) => name.endsWith(".tmp")),
    false,
  );
});
