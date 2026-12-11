import { getBridgeSessionGrant } from "./bridge.functions";
import { BridgeConnection } from "./bridge-connection";
import { isPaperPrintOrigin, type PaperPrintOrigin } from "./bridge-origins";

const protocol = "paperprint.bridge.v1";
const address = "ws://127.0.0.1:17171/bridge/v1";
const uuid = /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i;
const digest = /^[A-Za-z0-9_-]{43}$/;
const sessionExpiry = new WeakMap<WebSocket, number>();
type SessionBinding = { installationId: string; publicKey: string; keyFingerprint: string; browserChallenge: string; origin: PaperPrintOrigin };
const sessions = new WeakMap<WebSocket, SessionBinding>();

function fromBase64(value: string) {
  const standard = value.replace(/-/g, "+").replace(/_/g, "/");
  return Uint8Array.from(atob(standard.padEnd(Math.ceil(standard.length / 4) * 4, "=")), (glyph) => glyph.charCodeAt(0));
}

function encode(bytes: Uint8Array) {
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function nextMessage(socket: WebSocket, milliseconds: number): Promise<Record<string, unknown>> {
  return new Promise((resolve, reject) => {
    const timer = window.setTimeout(() => finish(() => reject(new Error("Bridge did not respond in time."))), milliseconds);
    function finish(action: () => void) {
      window.clearTimeout(timer);
      socket.removeEventListener("message", onMessage);
      socket.removeEventListener("error", closed);
      socket.removeEventListener("close", closed);
      action();
    }
    function closed() {
      finish(() => reject(new Error("Could not reach Bridge. Check that the app is listening and Chrome allows access to apps on this device.")));
    }
    function onMessage(message: MessageEvent) {
      finish(() => {
        try {
          if (typeof message.data !== "string" || message.data.length > 262144) throw new Error();
          const decoded: unknown = JSON.parse(message.data);
          if (!decoded || typeof decoded !== "object" || Array.isArray(decoded)) throw new Error();
          resolve(decoded as Record<string, unknown>);
        } catch {
          reject(new Error("Invalid Bridge response."));
        }
      });
    }
    socket.addEventListener("message", onMessage);
    socket.addEventListener("error", closed);
    socket.addEventListener("close", closed);
  });
}

async function openPaperPrintBridge(shopId: string, pairingCode?: string) {
  const origin = window.location.origin;
  if (!isPaperPrintOrigin(origin) || window.self !== window.top || !uuid.test(shopId)) {
    throw new Error("Open the published shop dashboard to connect Bridge.");
  }
  const socket = new WebSocket(address, protocol);
  try {
    const hello = await nextMessage(socket, 9000);
    const body = hello.body as Record<string, unknown> | undefined;
    const installationId = body?.installationId;
    const publicKey = body?.installationPublicKey;
    const keyFingerprint = body?.keyFingerprint;
    const challenge = body?.challenge;
    if (body?.mode === "diagnostics") throw new Error("In PaperPrint Bridge, open Settings and select Get pairing code first.");
    if (hello.type !== "hello" || hello.v !== 1 || socket.protocol !== protocol ||
        typeof installationId !== "string" || !uuid.test(installationId) ||
        typeof publicKey !== "string" || !/^[A-Za-z0-9_-]{122}$/.test(publicKey) ||
        typeof keyFingerprint !== "string" || !digest.test(keyFingerprint) ||
        typeof challenge !== "string" || !/^[A-F0-9]{64}$/.test(challenge)) {
      throw new Error("Bridge is in diagnostics mode or uses an incompatible protocol.");
    }
    const spki = fromBase64(publicKey);
    const observedFingerprint = encode(new Uint8Array(await crypto.subtle.digest("SHA-256", spki)));
    const bindingKey = `paperprint.bridge.binding.${shopId}`;
    const binding = `${installationId}.${keyFingerprint}`;
    if (observedFingerprint !== keyFingerprint) throw new Error("The Bridge installation key did not match.");
    if (!pairingCode && localStorage.getItem(bindingKey) !== binding) throw new Error("Pair this browser with Bridge first.");
    if (pairingCode && !/^[A-Za-z0-9_-]{32}$/.test(pairingCode)) throw new Error("Enter the current pairing code from Bridge.");

    const browserChallenge = encode(crypto.getRandomValues(new Uint8Array(32)));
    const pairingHash = pairingCode
      ? encode(new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(pairingCode))))
      : undefined;
    const { grant } = await getBridgeSessionGrant({
      data: { shopId, installationId, keyFingerprint, challenge, browserChallenge, pairingHash, origin },
    });
    const requestId = crypto.randomUUID();
    if (socket.readyState !== WebSocket.OPEN) throw new Error("Bridge disconnected during setup.");
    const result = nextMessage(socket, 120000);
    socket.send(JSON.stringify({ v: 1, type: "authenticate", requestId, body: { grant } }));
    const reply = await result;
    const receipt = reply.body as Record<string, unknown> | undefined;
    const expires = receipt?.sessionExpiresUnix;
    if (reply.type !== "authenticated" || reply.v !== 1 || reply.requestId !== requestId ||
        receipt?.browserChallenge !== browserChallenge || typeof receipt.proof !== "string" ||
        typeof expires !== "number" || !Number.isSafeInteger(expires) ||
        expires <= Math.floor(Date.now() / 1000) || expires > Math.floor(Date.now() / 1000) + 920) {
      throw new Error("Bridge authentication failed or the pairing request expired.");
    }
    const key = await crypto.subtle.importKey("spki", spki, { name: "ECDSA", namedCurve: "P-256" }, false, ["verify"]);
    const proof = new TextEncoder().encode(JSON.stringify({ aud: protocol, installationId, shopId, origin, browserChallenge, expires }));
    if (!await crypto.subtle.verify({ name: "ECDSA", hash: "SHA-256" }, key, fromBase64(receipt.proof), proof)) {
      throw new Error("Bridge could not prove its installation identity.");
    }
    localStorage.setItem(bindingKey, binding);
    sessionExpiry.set(socket, expires * 1000);
    sessions.set(socket, { installationId, publicKey, keyFingerprint, browserChallenge, origin });
    return socket;
  } catch (error) {
    socket.close();
    throw error;
  }
}

/** Call only from the Connect Bridge button. Dispose on logout or dashboard navigation. */
export async function connectPaperPrintFromClick(
  shopId: string,
  pairingCode: string | undefined,
  status: (state: "connected" | "reconnecting", detail?: string) => void,
  reconcile?: (connection: BridgeConnection) => Promise<void>,
) {
  let firstSocket: WebSocket | undefined = await openPaperPrintBridge(shopId, pairingCode);
  const binding = sessions.get(firstSocket)!;
  async function open() {
    if (firstSocket) {
      const connected = firstSocket;
      firstSocket = undefined;
      if (connected.readyState === WebSocket.OPEN) return connected;
    }
    if (!localStorage.getItem(`paperprint.bridge.binding.${shopId}`))
      throw new Error("Use Connect Bridge on this dashboard to pair this browser.");
    // Older Chrome builds may not expose this descriptor. WebSocket still enforces access.
    const permission = await navigator.permissions?.query({
      name: "loopback-network" as PermissionName,
    }).catch(() => undefined);
    if (permission?.state === "denied") {
      throw new Error("In Chrome’s site settings, allow this site to access apps on this device, then reopen the dashboard.");
    }
    if (permission?.state === "prompt") throw new Error("Use Connect Bridge to grant browser access.");
    return openPaperPrintBridge(shopId);
  }
  const connection = new BridgeConnection(open);
  const wake = () => connection.refresh();
  window.addEventListener("online", wake);
  window.addEventListener("pageshow", wake);
  document.addEventListener("visibilitychange", wake);
  connection.start({ sessionExpiresAt: (socket) => sessionExpiry.get(socket), status, reconcile });
  return {
    binding,
    connection,
    dispose() {
      window.removeEventListener("online", wake);
      window.removeEventListener("pageshow", wake);
      document.removeEventListener("visibilitychange", wake);
      firstSocket?.close();
      firstSocket = undefined;
      connection.disconnect();
    },
  };
}

export function preparePaperPrintDocument(connection: BridgeConnection, preparationGrant: string) {
  return connection.request("jobs.prepare", { grant: preparationGrant }, 5 * 60_000);
}

export function requestSignedBridgeCommand(connection: BridgeConnection,
  command: "jobs.submit" | "jobs.prepare" | "jobs.cancel", grant: (session: SessionBinding) => Promise<string>) {
  return connection.request(command, async (socket) => {
    const session = sessions.get(socket);
    if (!session) throw new Error("Bridge has no authenticated signing session.");
    return { grant: await grant(session) };
  }, command === "jobs.prepare" ? 5 * 60_000 : 10_000);
}
