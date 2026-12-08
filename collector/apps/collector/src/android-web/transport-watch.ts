import { createConnection, type Socket } from "node:net";

export interface TransportWatch {
  // The same object means the host has continuously observed the same live emulator transports.
  snapshot(): ReadonlyMap<string, string> | undefined;
  close(): void;
}

function onlineTransports(list: string) {
  const result = new Map<string, string>();
  for (const line of list.split("\n")) {
    const [serial, state, ...fields] = line.trim().split(/\s+/u);
    if (!serial || !/^emulator-\d{4,5}$/u.test(serial) || state !== "device") continue;
    const transport = fields.find((field) => /^transport_id:\d+$/u.test(field));
    if (transport) result.set(serial, transport.slice("transport_id:".length));
  }
  return result;
}

// Subscribe once to the local adb server's transport list. This host service opens no device
// shell, browser or port forward. The adb binaries run with an allowlisted environment and use
// the default loopback server. An old or unavailable server leaves the fresh identification path active.
export function watchAdbTransports(signal: AbortSignal, port = 5037): TransportWatch {
  let socket: Socket | undefined;
  let current: ReadonlyMap<string, string> | undefined;
  let receiving = true;
  let retryAfter = 0;
  let closed = false;

  function connect() {
    if (closed || socket || Date.now() < retryAfter) return;
    const connection = createConnection({ host: "127.0.0.1", port });
    socket = connection;
    receiving = true;
    const lost = () => {
      if (socket !== connection) return;
      current = undefined;
      socket = undefined;
      retryAfter = Date.now() + 5_000;
      connection.destroy();
    };
    connection.setTimeout(2_000, lost);
    connection.once("error", lost);
    connection.once("end", lost);
    connection.once("close", lost);
    connection.once("connect", () => {
      const service = "host:track-devices-l";
      connection.write(service.length.toString(16).padStart(4, "0") + service);
    });
    // ADB smart sockets answer OKAY followed by repeated 4-hex-digit byte lengths and lists.
    // latin1 keeps one character per byte even if a device description contains Unicode.
    let buffer = "";
    let accepted = false;
    connection.setEncoding("latin1");
    connection.on("data", (chunk: string) => {
      if (socket !== connection) return;
      receiving = true;
      buffer += chunk;
      if (!accepted) {
        if (buffer.length < 4) return;
        if (!buffer.startsWith("OKAY")) return lost();
        accepted = true;
        buffer = buffer.slice(4);
      }
      while (buffer.length >= 4) {
        const header = buffer.slice(0, 4);
        if (!/^[\da-f]{4}$/iu.test(header)) return lost();
        const end = 4 + parseInt(header, 16);
        if (buffer.length < end) return;
        const next = onlineTransports(buffer.slice(4, end));
        buffer = buffer.slice(end);
        connection.setTimeout(0);
        if (current?.size !== next.size || [...next].some(([s, id]) => current?.get(s) !== id))
          current = next;
      }
      receiving = buffer.length > 0;
    });
  }
  function close() {
    closed = true;
    current = undefined;
    socket?.destroy();
    socket = undefined;
    signal.removeEventListener("abort", close);
  }
  if (signal.aborted) close();
  else {
    signal.addEventListener("abort", close, { once: true });
    connect();
  }
  return {
    snapshot() {
      connect();
      return receiving ? undefined : current;
    },
    close,
  };
}
