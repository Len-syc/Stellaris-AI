import assert from "node:assert/strict";
import test from "node:test";
import { createJiti } from "jiti";

const jiti = createJiti(import.meta.url);
const { AgentApiError, readAgentResponse } = await jiti.import("./agent-client.ts");

test("agent API errors preserve the stable code, status, and server message", async () => {
  const response = new Response(JSON.stringify({
    error: "The active Stellaris save changed.",
    code: "context_mismatch",
  }), {
    status: 409,
    headers: { "Content-Type": "application/json" },
  });

  await assert.rejects(
    () => readAgentResponse(response),
    (error) => {
      assert.ok(error instanceof AgentApiError);
      assert.equal(error.code, "context_mismatch");
      assert.equal(error.status, 409);
      assert.equal(error.message, "The active Stellaris save changed.");
      return true;
    },
  );
});

test("agent API success returns session and command data", async () => {
  const response = new Response(JSON.stringify({
    success: true,
    sessionId: "session-1",
    data: { ok: true },
  }), {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });

  const result = await readAgentResponse(response);
  assert.equal(result.sessionId, "session-1");
  assert.deepEqual(result.data, { ok: true });
});
