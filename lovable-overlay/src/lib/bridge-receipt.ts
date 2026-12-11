const base64url = /^[A-Za-z0-9_-]+$/;
const states = new Set([
  "Accepted", "Preparing", "Submitting", "SentToWindows", "NeedsReview", "Confirmed",
  "FailedBeforeSubmit", "CancelledBeforeSubmit", "OperatorClosed",
]);

function decode(value: string) {
  if (!base64url.test(value)) throw new Error("Invalid Bridge receipt encoding.");
  const standard = value.replace(/-/g, "+").replace(/_/g, "/");
  return Uint8Array.from(atob(standard), (character) => character.charCodeAt(0));
}

export async function verifyBridgeJobReceipt(
  signedReceipt: string,
  pinnedPublicKey: string,
  expected: { installationId: string; shopId: string; attemptId: string; minimumRevision: number },
) {
  if (signedReceipt.length > 65536) throw new Error("Bridge receipt is too large.");
  const parts = signedReceipt.split(".");
  if (parts.length !== 2) throw new Error("Invalid Bridge receipt.");
  const [payload, signature] = parts.map(decode);
  const key = await crypto.subtle.importKey("spki", decode(pinnedPublicKey), { name: "ECDSA", namedCurve: "P-256" }, false, ["verify"]);
  if (signature.length !== 64 || !await crypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, key, signature, payload)) {
    throw new Error("Bridge receipt signature did not match the paired installation.");
  }
  const status = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(payload));
  if (status?.installationId !== expected.installationId || status.shopId !== expected.shopId ||
      status.attemptId !== expected.attemptId || !Number.isSafeInteger(status.revision) ||
      status.revision < expected.minimumRevision || !states.has(status.state)) {
    throw new Error("Bridge receipt does not match the persisted job or revision.");
  }
  return status as { installationId: string; shopId: string; attemptId: string; revision: number; state: string };
}
