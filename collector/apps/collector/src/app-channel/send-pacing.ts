import type { LedgerEntry } from "./evidence.ts";

export interface SendPacingOptions {
  deviceSeconds: number;
  platformSeconds: number;
  jitterSeconds: number;
}

export const DEFAULT_SEND_PACING: SendPacingOptions = {
  deviceSeconds: 300,
  platformSeconds: 120,
  jitterSeconds: 60,
};

// Terminal-local admission deadlines, not delays inside an App or a lease. Retain only
// the latest deadline per key, even if the ledger is replayed out of order.
export class SendPacing {
  private readonly devices = new Map<string, number>();
  private readonly platforms = new Map<string, number>();

  constructor(private readonly options: SendPacingOptions = DEFAULT_SEND_PACING) {}

  noteSent(entry: Pick<LedgerEntry, "answerId" | "deviceId" | "platformCode" | "sentAt">): void {
    // Answer IDs are random UUIDs. Reuse the same draw on restart, never re-roll on a poll.
    const { deviceSeconds, platformSeconds, jitterSeconds } = this.options;
    const extra = Number.parseInt(entry.answerId.slice(0, 8), 16) % (jitterSeconds + 1);
    const at = Date.parse(entry.sentAt) + extra * 1000;
    this.devices.set(
      entry.deviceId,
      Math.max(this.deviceAt(entry.deviceId), at + deviceSeconds * 1000),
    );
    this.platforms.set(
      entry.platformCode,
      Math.max(this.platformAt(entry.platformCode), at + platformSeconds * 1000),
    );
  }

  deviceAt(deviceId: string): number {
    return this.devices.get(deviceId) ?? 0;
  }

  platformAt(platformCode: string): number {
    return this.platforms.get(platformCode) ?? 0;
  }
}
