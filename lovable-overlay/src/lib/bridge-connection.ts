type Envelope = { v: number; type: string; requestId: string; body: unknown };
type Pending = { resolve: (result: Envelope) => void; reject: (error: Error) => void; timer: ReturnType<typeof setTimeout> };
type Monitoring = {
  sessionExpiresAt: (socket: WebSocket) => number | undefined;
  status: (state: "connected" | "reconnecting", detail?: string) => void;
  reconcile?: (connection: BridgeConnection) => Promise<void>;
};

/** Sends each command once. Monitoring reconnects and runs read-only reconciliation. */
export class BridgeConnection {
  private socket?: WebSocket;
  private opening?: Promise<WebSocket>;
  private generation = 0;
  private pending = new Map<string, Pending>();
  private monitoring?: Monitoring;
  private monitorTimer?: ReturnType<typeof setTimeout>;
  private checking = false;
  private failures = 0;
  private reconciled?: WebSocket;

  private readonly open: () => Promise<WebSocket>;
  constructor(open: () => Promise<WebSocket>) { this.open = open; }

  get connected() { return this.socket?.readyState === 1; }

  start(monitoring: Monitoring) {
    this.monitoring = monitoring;
    this.refresh();
  }

  refresh() {
    this.schedule(0);
  }

  async request(type: string, body: object | ((socket: WebSocket) => Promise<object>), milliseconds = 10000) {
    const socket = await this.connect();
    const payload = typeof body === "function" ? await body(socket) : body;
    if (this.socket !== socket || socket.readyState !== 1) throw new Error("Bridge session changed before the command was sent.");
    const requestId = crypto.randomUUID();
    return new Promise<Envelope>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(requestId);
        reject(new Error("Bridge response timed out. Check the original attempt before retrying."));
      }, milliseconds);
      this.pending.set(requestId, { resolve, reject, timer });
      try { socket.send(JSON.stringify({ v: 1, type, requestId, body: payload })); }
      catch {
        clearTimeout(timer);
        this.pending.delete(requestId);
        reject(new Error("Bridge disconnected while sending. Check the original attempt."));
      }
    });
  }

  disconnect() {
    this.monitoring = undefined;
    clearTimeout(this.monitorTimer);
    this.closeSocket();
  }

  private closeSocket() {
    this.generation++;
    this.opening = undefined;
    const socket = this.socket;
    this.socket = undefined;
    socket?.close();
    this.rejectPending();
  }

  private async connect() {
    if (this.socket?.readyState === 1) return this.socket;
    if (this.socket) this.closeSocket();
    if (this.opening) return this.opening;
    const generation = this.generation;
    const opening = this.open().then((socket) => {
      if (generation !== this.generation || socket.readyState !== 1) {
        socket.close();
        throw new Error("Bridge connection closed during setup.");
      }
      this.socket = socket;
      socket.addEventListener("message", (event) => {
        if (this.socket !== socket || typeof event.data !== "string" || event.data.length > 262144) return;
        try {
          const envelope: Envelope = JSON.parse(event.data);
          if (envelope.v !== 1 || typeof envelope.requestId !== "string") return;
          const pending = this.pending.get(envelope.requestId);
          if (!pending) return;
          this.pending.delete(envelope.requestId);
          clearTimeout(pending.timer);
          pending.resolve(envelope);
        } catch { /* Ignore malformed frames; pending requests retain their timeouts. */ }
      });
      socket.addEventListener("close", () => {
        if (this.socket !== socket) return;
        this.socket = undefined;
        this.rejectPending();
        this.refresh();
      });
      return socket;
    }).finally(() => {
      if (this.opening === opening) this.opening = undefined;
    });
    this.opening = opening;
    return opening;
  }

  private schedule(delay: number) {
    clearTimeout(this.monitorTimer);
    if (this.monitoring) this.monitorTimer = setTimeout(() => void this.check(), delay);
  }

  private async check() {
    const monitoring = this.monitoring;
    if (!monitoring || this.checking) return;
    this.checking = true;
    let delay = 10_000;
    try {
      if (this.pending.size !== 0) return;
      const expiry = this.socket && monitoring.sessionExpiresAt(this.socket);
      if (expiry && expiry - Date.now() < 60_000) this.closeSocket();
      const socket = await this.connect();
      const health = await this.request("bridge.health", {}, 5000);
      if (health.type !== "bridge.health") throw new Error("Bridge authentication expired or health check failed.");
      if (this.monitoring !== monitoring) return;
      if (this.reconciled !== socket) {
        await monitoring.reconcile?.(this);
        this.reconciled = socket;
      }
      if (this.monitoring !== monitoring) return;
      this.failures = 0;
      monitoring.status("connected");
    } catch (error) {
      if (this.monitoring !== monitoring) return;
      if (this.pending.size === 0) this.closeSocket();
      this.failures = Math.min(this.failures + 1, 6);
      delay = Math.min(1000 * 2 ** (this.failures - 1), 30_000);
      monitoring.status("reconnecting", error instanceof Error ? error.message : "Check Bridge and Chrome’s local-network permission.");
    } finally {
      this.checking = false;
      if (this.monitoring) this.schedule(this.monitoring === monitoring ? delay : 0);
    }
  }

  private rejectPending() {
    for (const request of this.pending.values()) {
      clearTimeout(request.timer);
      request.reject(new Error("Bridge disconnected. Reconcile the existing attempt."));
    }
    this.pending.clear();
  }
}
