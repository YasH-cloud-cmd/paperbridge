import { createPrivateKey, createPublicKey, randomUUID, sign } from "node:crypto";

const protocol = "paperprint.bridge.v1";
const issuer = "https://paperprint.app";

export interface BridgeGrantRequest {
  origin: string;
  installationId: string;
  keyFingerprint: string;
  challenge: string;
  browserChallenge: string;
  pairingHash?: string;
}

function readSigner() {
  const pem = process.env.PAPERBRIDGE_SIGNER_PRIVATE_KEY_B64;
  const kid = process.env.PAPERBRIDGE_SIGNER_KEY_ID;
  if (!pem || !kid) throw new Error("The shop bridge signer is unavailable.");
  const key = createPrivateKey(Buffer.from(pem, "base64"));
  if (key.asymmetricKeyType !== "ec" || key.asymmetricKeyDetails?.namedCurve !== "prime256v1") {
    throw new Error("The shop bridge signer has an invalid key.");
  }
  if (kid.length > 128 || !kid.trim()) throw new Error("The shop bridge signer has an invalid key ID.");
  return { key, kid };
}

export function publishedBridgeSigner() {
  const { key, kid } = readSigner();
  return { KeyId: kid, PublicKeyPem: createPublicKey(key).export({ type: "spki", format: "pem" }) };
}

export function issueBridgeSessionGrant(input: BridgeGrantRequest, shop: { id: string; name: string }) {
  if (input.origin !== issuer && input.origin !== "https://paperprint.ink") throw new Error("Unknown PaperPrint origin.");
  const { key, kid } = readSigner();
  const now = Math.floor(Date.now() / 1000);
  const claims = {
    iss: issuer,
    aud: protocol,
    iat: now,
    exp: now + 90,
    jti: randomUUID(),
    kind: input.pairingHash ? "pair" : "session",
    installationId: input.installationId,
    shopId: shop.id,
    origin: input.origin,
    challenge: input.challenge,
    keyFingerprint: input.keyFingerprint,
    browserChallenge: input.browserChallenge,
    ...(input.pairingHash ? { pairingHash: input.pairingHash, shopLabel: shop.name } : {}),
  };
  const header = Buffer.from(JSON.stringify({ alg: "ES256", kid, typ: "JWT" })).toString("base64url");
  const payload = Buffer.from(JSON.stringify(claims)).toString("base64url");
  const bytes = `${header}.${payload}`;
  const signature = sign("sha256", Buffer.from(bytes), { key, dsaEncoding: "ieee-p1363" }).toString("base64url");
  return { grant: `${bytes}.${signature}` };
}
