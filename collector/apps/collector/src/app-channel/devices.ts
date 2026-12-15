import type { AppDeviceDetailState } from "@aivc/contracts";
import type { DeviceDeclaration } from "./bindings.ts";
import type { CommandResult, CommandRunner } from "./command.ts";
import { AppChannelError, AppSetupError, type AppFailureCode } from "./failure.ts";

// adb access to the declared emulators (design §3). A device is identified by its AVD name; the
// serial is looked up on every inspection because it changes with the emulator port. Nothing
// here changes a device: properties are read and compared, never set.

export interface DeviceActual {
  androidVersion: string;
  abi: string;
  pageSize: string;
  locale: string;
  timezone: string;
}
export type DeviceField = keyof DeviceActual;
const DEVICE_FIELDS: readonly DeviceField[] = [
  "androidVersion",
  "abi",
  "pageSize",
  "locale",
  "timezone",
];

export interface DeviceState {
  deviceId: string;
  // null: no running emulator reports this AVD name (or two do).
  serial: string | null;
  bootCompleted: boolean;
  actual: DeviceActual | null;
  // Declared fields whose actual value differs.
  mismatches: DeviceField[];
  failure: Extract<AppFailureCode, "device_offline" | "device_config_mismatch"> | null;
}

export interface DeviceInspectorOptions {
  runner: CommandRunner;
  devices: readonly DeviceDeclaration[];
  adbPath?: string;
  timeoutMs?: number;
}

const EMULATOR_SERIAL = /^emulator-\d{4,5}$/u;
const PAGE_SIZES: Record<string, string> = { "4096": "4k", "16384": "16k" };

// `adb devices`: one "<serial>\t<state>" line per device after a header line.
export function parseAdbDevices(output: string): string[] {
  return output
    .split(/\r?\n/u)
    .map((line) => /^(\S+)\t(\S+)$/u.exec(line.trim()))
    .filter((match): match is RegExpExecArray => match !== null && match[2] === "device")
    .map((match) => match[1]!)
    .filter((serial) => EMULATOR_SERIAL.test(serial));
}
// `adb emu avd name`: the AVD name, then "OK".
export function parseAvdName(output: string): string | undefined {
  const lines = output
    .split(/\r?\n/u)
    .map((line) => line.trim())
    .filter(Boolean);
  return lines.length === 2 && lines[1] === "OK" ? lines[0] : undefined;
}
// `dumpsys package <pkg>`: the versionName of that package's own "Package [<pkg>]" block.
export function parseInstalledVersion(output: string, packageName: string): string | null {
  const lines = output.split(/\r?\n/u);
  const start = lines.findIndex((line) => line.trim().startsWith(`Package [${packageName}]`));
  if (start === -1) return null;
  for (const line of lines.slice(start + 1)) {
    if (/^\s*Package \[/u.test(line)) break;
    const match = /^\s*versionName=(\S+)/u.exec(line);
    if (match) return match[1]!;
  }
  return null;
}

export class DeviceInspector {
  private readonly runner: CommandRunner;
  private readonly declared: ReadonlyMap<string, DeviceDeclaration>;
  private readonly adbPath: string;
  private readonly timeoutMs: number;
  private serials = new Map<string, string>();
  private ambiguous = new Set<string>();
  private unidentified = false;
  private lookupSequence = 0;
  private latestLookup = 0;

  constructor(options: DeviceInspectorOptions) {
    this.runner = options.runner;
    this.declared = new Map(options.devices.map((device) => [device.id, device]));
    this.adbPath = options.adbPath ?? "adb";
    this.timeoutMs = options.timeoutMs ?? 15_000;
  }

  // Serial of a declared device from the latest completed online check or inspection.
  serialOf(deviceId: string): string | undefined {
    return this.serials.get(deviceId);
  }

  // Lists running emulators, asks each for its AVD name (an emulator-console query that does not
  // enter the guest) and from then on talks only to those whose name is declared. Physical
  // devices and undeclared emulators never receive a shell command.
  private async resolveSerials() {
    const lookup = ++this.lookupSequence;
    const listed = await this.adb(["devices"]);
    if (listed.code !== 0) throw new AppSetupError("adb_unavailable");
    const found = new Map<string, string[]>();
    let unidentified = false;
    await Promise.all(
      parseAdbDevices(listed.stdout).map(async (serial) => {
        const named = await this.adb(["-s", serial, "emu", "avd", "name"]);
        const name = named.code === 0 ? parseAvdName(named.stdout) : undefined;
        // An emulator that cannot name itself may be any declaration that was not found.
        if (name === undefined) unidentified = true;
        else if (this.declared.has(name)) found.set(name, [...(found.get(name) ?? []), serial]);
      }),
    );
    // A slower background scan must not replace a newer mapping used by an active capture.
    if (lookup > this.latestLookup) {
      this.latestLookup = lookup;
      this.unidentified = unidentified;
      this.ambiguous = new Set(
        [...found].filter(([, serials]) => serials.length > 1).map(([id]) => id),
      );
      this.serials = new Map(
        [...found].flatMap(([name, serials]) =>
          // Two emulators claiming one AVD name cannot be told apart: treat the device as offline.
          serials.length === 1 ? [[name, serials[0]!] as const] : [],
        ),
      );
    }
    return { serials: this.serials, ambiguous: this.ambiguous, unidentified: this.unidentified };
  }

  // The monitor covers every declaration, including devices without enabled bindings. Only a
  // failed `adb devices` makes every declaration `adb_unavailable`; a console or boot query that
  // fails affects the declarations it could concern, so one stuck emulator never takes a healthy
  // one out of dispatch.
  async scanDevices(): Promise<Map<string, AppDeviceDetailState>> {
    let resolved: Awaited<ReturnType<DeviceInspector["resolveSerials"]>>;
    try {
      resolved = await this.resolveSerials();
    } catch (error) {
      if (!(error instanceof AppSetupError) || error.code !== "adb_unavailable") throw error;
      return new Map([...this.declared.keys()].map((id) => [id, "adb_unavailable"]));
    }
    const { serials, ambiguous, unidentified } = resolved;
    const states = new Map<string, AppDeviceDetailState>();
    await Promise.all(
      [...this.declared.keys()].map(async (id) => {
        const serial = serials.get(id);
        if (!serial) {
          states.set(
            id,
            ambiguous.has(id) ? "ambiguous" : unidentified ? "adb_unavailable" : "not_running",
          );
          return;
        }
        const boot = await this.adb(["-s", serial, "shell", "getprop", "sys.boot_completed"]);
        states.set(
          id,
          boot.code !== 0 ? "adb_unavailable" : boot.stdout.trim() === "1" ? "ready" : "booting",
        );
      }),
    );
    // Declaration order, whatever order the queries finished in.
    return new Map([...this.declared.keys()].map((id) => [id, states.get(id)!]));
  }

  // device-v1 admission: only resolve the declared identity and confirm that Android is online.
  // Never read an App/version, account, UI, locale, or the trial's configuration/limit files.
  async onlineDevices(deviceId?: string): Promise<Map<string, string>> {
    const { serials: resolved } = await this.resolveSerials();
    const online = await Promise.all(
      [...resolved]
        .filter(([id]) => !deviceId || id === deviceId)
        .map(async ([id, serial]) => {
          const boot = await this.adb(["-s", serial, "shell", "getprop", "sys.boot_completed"]);
          return boot.code === 0 && boot.stdout.trim() === "1" ? [[id, serial] as const] : [];
        }),
    );
    return new Map(online.flat());
  }

  async inspectAll(deviceId?: string): Promise<Map<string, DeviceState>> {
    const { serials: resolved } = await this.resolveSerials();
    const states = await Promise.all(
      [...this.declared.values()]
        .filter((device) => !deviceId || device.id === deviceId)
        .map((device) => this.inspect(device, resolved.get(device.id) ?? null)),
    );
    return new Map(states.map((state) => [state.deviceId, state]));
  }

  // Installed versionName of a package on a declared, online device; null when not installed.
  async installedAppVersion(
    deviceId: string,
    packageName: string,
    expectedSerial?: string,
  ): Promise<string | null> {
    const serial = this.serials.get(deviceId);
    if (
      !this.declared.has(deviceId) ||
      !serial ||
      (expectedSerial !== undefined && serial !== expectedSerial)
    )
      throw new AppChannelError("device_offline");
    const result = await this.adb(["-s", serial, "shell", "dumpsys", "package", packageName]);
    if (result.code !== 0) throw new AppChannelError("device_offline");
    return parseInstalledVersion(result.stdout, packageName);
  }

  private async inspect(device: DeviceDeclaration, serial: string | null): Promise<DeviceState> {
    const offline: DeviceState = {
      deviceId: device.id,
      serial,
      bootCompleted: false,
      actual: null,
      mismatches: [],
      failure: "device_offline",
    };
    if (serial === null) return offline;
    const read = async (args: string[]) => {
      const result = await this.adb(["-s", serial, "shell", ...args]);
      return result.code === 0 ? result.stdout.trim() : undefined;
    };
    if ((await read(["getprop", "sys.boot_completed"])) !== "1") return offline;
    const [androidVersion, abi, pageSize, locales, timezone] = await Promise.all([
      read(["getprop", "ro.build.version.release"]),
      read(["getprop", "ro.product.cpu.abi"]),
      read(["getconf", "PAGE_SIZE"]),
      read(["settings", "get", "system", "system_locales"]),
      read(["getprop", "persist.sys.timezone"]),
    ]);
    if (
      androidVersion === undefined ||
      abi === undefined ||
      pageSize === undefined ||
      locales === undefined ||
      timezone === undefined
    )
      return offline;
    // Android 9 on LDPlayer can return the literal "null" even with an active
    // locale. Use the persisted system locale, never the declared language.
    const language = locales === "null" ? await read(["getprop", "persist.sys.locale"]) : locales;
    if (!language || language === "null") return offline;
    const actual: DeviceActual = {
      androidVersion,
      abi,
      pageSize: PAGE_SIZES[pageSize] ?? pageSize,
      // The first entry of the locale list is the language apps render in.
      locale: language.split(",")[0]!.trim(),
      timezone,
    };
    const mismatches = DEVICE_FIELDS.filter((field) => actual[field] !== device[field]);
    return {
      deviceId: device.id,
      serial,
      bootCompleted: true,
      actual,
      mismatches,
      failure: mismatches.length > 0 ? "device_config_mismatch" : null,
    };
  }

  private adb(args: string[]): Promise<CommandResult> {
    return this.runner.run(this.adbPath, args, { timeoutMs: this.timeoutMs });
  }
}
