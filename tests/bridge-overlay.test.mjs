import { test } from "node:test";
import assert from "node:assert/strict";
import { createPublicKey, generateKeyPairSync, verify } from "node:crypto";
import { issueBridgeSessionGrant, publishedBridgeSigner } from "../lovable-overlay/src/lib/bridge-session.server.ts";
import { BridgeConnection } from "../lovable-overlay/src/lib/bridge-connection.ts";
import { toBridgeOptions } from "../lovable-overlay/src/lib/bridge-print-settings.ts";
import { advanceBridgeOrder } from "../lovable-overlay/src/lib/bridge-order-sequence.ts";
import { verifyBridgeJobReceipt } from "../lovable-overlay/src/lib/bridge-receipt.ts";

test("the published key verifies grants for the canonical PaperPrint origin", () => {
  const { privateKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
  const previousKey = process.env.PAPERBRIDGE_SIGNER_PRIVATE_KEY_B64;
  const previousId = process.env.PAPERBRIDGE_SIGNER_KEY_ID;
  process.env.PAPERBRIDGE_SIGNER_PRIVATE_KEY_B64 = Buffer.from(privateKey.export({ type: "pkcs8", format: "pem" })).toString("base64");
  process.env.PAPERBRIDGE_SIGNER_KEY_ID = "fixture-v1";
  try {
    const published = publishedBridgeSigner();
    assert.deepEqual(Object.keys(published), ["KeyId", "PublicKeyPem"]);
    assert.match(published.PublicKeyPem, /^-----BEGIN PUBLIC KEY-----/);
    for (const origin of ["https://paperprint.app", "https://paperprint.ink"]) {
      const { grant } = issueBridgeSessionGrant({
        installationId: "installation", keyFingerprint: "fingerprint", challenge: "challenge", browserChallenge: "browser", origin,
      }, { id: "shop", name: "Shop" });
      const [header, payload, signature] = grant.split(".");
      assert.equal(JSON.parse(Buffer.from(header, "base64url")).kid, published.KeyId);
      const claims = JSON.parse(Buffer.from(payload, "base64url"));
      assert.equal(claims.iss, "https://paperprint.app");
      assert.equal(claims.origin, origin);
      assert.ok(verify("sha256", Buffer.from(`${header}.${payload}`),
        { key: createPublicKey(published.PublicKeyPem), dsaEncoding: "ieee-p1363" }, Buffer.from(signature, "base64url")));
    }
  } finally {
    if (previousKey === undefined) delete process.env.PAPERBRIDGE_SIGNER_PRIVATE_KEY_B64;
    else process.env.PAPERBRIDGE_SIGNER_PRIVATE_KEY_B64 = previousKey;
    if (previousId === undefined) delete process.env.PAPERBRIDGE_SIGNER_KEY_ID;
    else process.env.PAPERBRIDGE_SIGNER_KEY_ID = previousId;
  }
});

test("PaperPrint settings preserve approved pages and Legal dimensions", () => {
  const options = {
    color: "mixed", sides: "mixed", size: "Legal", pageMode: "custom",
    range: "8, 2-4,, 3", colorRange: "4,2", duplexRange: "2-4", copies: 2,
  };
  assert.deepEqual(toBridgeOptions(options, 8, 4), {
    mode: { widthUm: 215900, heightUm: 355600, orientation: "portrait", ink: "mono", binding: "simplex", scale: "fit" },
    copies: 2, range: "2,3,4,8", colourRanges: "2,4", duplexRanges: "2,3,4",
  });
  assert.throws(() => toBridgeOptions(options, 8, 5), /PAGE_COUNT_MISMATCH/);
});

test("preserve authorized file order and stop the order on uncertain work", async () => {
  const files = [{ attemptId: "first", itemIndex: 0 }, { attemptId: "second", itemIndex: 1 }];
  const visited = [];
  const io = {
    async lookup(id) { visited.push(id); return { state: "NeedsReview" }; },
    async submit() { assert.fail("An existing uncertain attempt must not be submitted"); },
  };
  await assert.rejects(advanceBridgeOrder(files.toReversed(), io), /out of order/);
  assert.deepEqual(await advanceBridgeOrder(files, io), { complete: false, attemptId: "first", state: "NeedsReview" });
  assert.deepEqual(visited, ["first"]);
  assert.deepEqual(await advanceBridgeOrder(files, {
    async lookup(id) { return { state: id === "first" ? "Confirmed" : "SentToWindows" }; },
    async submit() { assert.fail("Reconciliation must preserve existing attempts"); },
  }), { complete: true, physicalComplete: false });
});

test("verify signed receipts and reject stale, foreign and tampered claims", async () => {
  const keys = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
  const key = Buffer.from(await crypto.subtle.exportKey("spki", keys.publicKey)).toString("base64url");
  const expected = { installationId: "paired", shopId: "shop", attemptId: "attempt", minimumRevision: 2 };
  const payload = Buffer.from(JSON.stringify({ ...expected, revision: 3, state: "SentToWindows" }));
  const signature = Buffer.from(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, keys.privateKey, payload)).toString("base64url");
  const receipt = `${payload.toString("base64url")}.${signature}`;
  assert.equal((await verifyBridgeJobReceipt(receipt, key, expected)).state, "SentToWindows");
  await assert.rejects(verifyBridgeJobReceipt(receipt, key, { ...expected, minimumRevision: 4 }), /persisted job or revision/);
  await assert.rejects(verifyBridgeJobReceipt(receipt, key, { ...expected, shopId: "other" }), /persisted job or revision/);
  await assert.rejects(verifyBridgeJobReceipt(`e30.${signature}`, key, expected), /signature/);
});

class FakeSocket extends EventTarget {
  readyState = 1;
  sent = [];
  send(text) { this.sent.push(JSON.parse(text)); }
  close() { this.readyState = 3; this.dispatchEvent(new Event("close")); }
  respond(requestId, result, type = "result") {
    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify({ v: 1, type, requestId, body: result }) }));
  }
}

test("correlate concurrent replies and reconnect without replaying a lost submit", async () => {
  const sockets = [];
  const bridge = new BridgeConnection(async () => {
    const socket = new FakeSocket();
    sockets.push(socket);
    return socket;
  });
  const first = bridge.request("printers.list", {});
  const second = bridge.request("jobs.get", { attemptId: "existing" });
  await new Promise(setImmediate);
  assert.equal(sockets.length, 1);
  const [a, b] = sockets[0].sent;
  sockets[0].respond("unrelated-id", "discard");
  sockets[0].respond(b.requestId, "job");
  sockets[0].respond(a.requestId, "printers");
  assert.equal((await first).body, "printers");
  assert.equal((await second).body, "job");

  const failed = bridge.request("jobs.submit", { grant: "fixture" });
  await new Promise(setImmediate);
  sockets[0].close();
  await assert.rejects(failed, /Reconcile/);
  const query = bridge.request("jobs.get", { attemptId: "existing" });
  await new Promise(setImmediate);
  assert.deepEqual(sockets[1].sent.map((request) => request.type), ["jobs.get"]);
  sockets[1].respond(sockets[1].sent[0].requestId, "accepted");
  assert.equal((await query).body, "accepted");
  bridge.disconnect();
});

test("do not send a session-bound grant after the connected socket closes", async () => {
  const socket = new FakeSocket();
  const bridge = new BridgeConnection(async () => socket);
  const building = Promise.withResolvers();
  const grant = Promise.withResolvers();
  const request = bridge.request("jobs.submit", async (selected) => {
    assert.equal(selected, socket);
    building.resolve();
    return grant.promise;
  });
  await building.promise;
  socket.close();
  grant.resolve({ grant: "issued-for-the-closed-session" });
  await assert.rejects(request, /session changed/);
  assert.deepEqual(socket.sent, []);
  bridge.disconnect();
});

test("dashboard monitoring connects, renews and reconciles without submitting work", async () => {
  const sockets = [];
  let expiry = Date.now() + 120_000;
  let connected = Promise.withResolvers();
  const bridge = new BridgeConnection(async () => {
    const socket = new FakeSocket();
    const send = socket.send.bind(socket);
    socket.send = (text) => {
      send(text);
      const { requestId, type } = JSON.parse(text);
      queueMicrotask(() => socket.respond(requestId, {}, type));
    };
    sockets.push(socket);
    return socket;
  });
  try {
    bridge.start({
      sessionExpiresAt: () => expiry,
      status: (state) => { if (state === "connected") connected.resolve(); },
      reconcile: async (connection) => { await connection.request("jobs.get", { attemptId: "existing" }); },
    });
    await connected.promise;
    assert.equal(sockets.length, 1);
    connected = Promise.withResolvers();
    expiry = Date.now() + 20_000;
    bridge.refresh();
    await connected.promise;
    assert.equal(sockets.length, 2);
    assert.equal(sockets[0].readyState, 3);
    for (const socket of sockets) assert.deepEqual(socket.sent.map((request) => request.type), ["bridge.health", "jobs.get"]);
  } finally {
    bridge.disconnect();
  }
});
