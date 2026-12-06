import { createHmac } from "node:crypto";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { mkdir, lstat, open, readdir, realpath, unlink } from "node:fs/promises";
import { join, parse, relative, resolve } from "node:path";
import { z } from "zod";
import { allowlistedEnvironment } from "../session-profile.ts";

const lifetime = 7 * 86_400_000;
const fileName = /^shot-([0-9a-f-]{36})-(\d{13})-([0-9a-f]{32})\.png$/u;
const exec = promisify(execFile);
// The script and executable are fixed. The runtime path is supplied as data through the environment.
const aclScript = String.raw`
$ErrorActionPreference='Stop'
$p=$env:DIAGNOSTIC_DIR
if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($p)).DriveType -ne 'Fixed') {throw 'local disk required'}
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$ids=@($sid.Value,'S-1-5-18','S-1-5-32-544')
$t=[Security.Principal.SecurityIdentifier]
$acl=Get-Acl -LiteralPath $p
if($acl.GetOwner($t).Value -notin $ids){throw 'unexpected owner'}
if($env:DIAGNOSTIC_NEW -eq 'yes'){
  $acl.SetAccessRuleProtection($true,$false)
  foreach($rule in $acl.GetAccessRules($true,$false,$t)){$acl.RemoveAccessRuleSpecific($rule)}
  foreach($who in $ids){
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($t::new($who),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
  }
  Set-Acl -LiteralPath $p -AclObject $acl
  $acl=Get-Acl -LiteralPath $p
}
if(!$acl.AreAccessRulesProtected){throw 'unrestricted inheritance'}
$allowed=@($acl.GetAccessRules($true,$true,$t) | Where-Object AccessControlType -eq Allow)
if(!$allowed.Count){throw 'no local ownership rules'}
foreach($rule in $allowed){if($rule.IdentityReference.Value -notin $ids){throw 'broad access'}}
`;
export class LocalDiagnostics {
  readonly directory: string;
  private readonly scope: Buffer;
  constructor(
    spool: string,
    nodeId: string,
    key: Buffer,
    readonly enabled: boolean,
  ) {
    this.scope = createHmac("sha256", key)
      .update("android-web-diagnostics/" + nodeId)
      .digest();
    this.directory = resolve(spool, "android-web-diagnostics-" + this.sign("directory"));
  }
  private sign(text: string) {
    return createHmac("sha256", this.scope).update(text).digest("hex").slice(0, 32);
  }
  private async ready(create: boolean) {
    let created = false;
    try {
      await lstat(this.directory);
    } catch (e) {
      if ((e as NodeJS.ErrnoException).code !== "ENOENT") throw e;
      if (!create) return false;
      const parent = resolve(this.directory, "..");
      await mkdir(parent, { recursive: true, mode: 0o700 });
      if (relative(parent, await realpath(parent)) !== "")
        throw new Error("diagnostic_path_invalid");
      try {
        await mkdir(this.directory, { mode: 0o700 });
        created = true;
      } catch (error) {
        if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error;
      }
    }
    const stat = await lstat(this.directory);
    if (
      !stat.isDirectory() ||
      stat.isSymbolicLink() ||
      relative(this.directory, await realpath(this.directory)) !== ""
    )
      throw new Error("diagnostic_path_invalid");
    if (process.platform === "win32") {
      if (!/^[a-z]:\\$/iu.test(parse(this.directory).root))
        throw new Error("diagnostic_path_invalid");
      await exec(
        join(
          process.env.SystemRoot ?? "C:\\Windows",
          "System32",
          "WindowsPowerShell",
          "v1.0",
          "powershell.exe",
        ),
        ["-NoProfile", "-NonInteractive", "-Command", aclScript],
        {
          windowsHide: true,
          timeout: 5000,
          env: {
            ...allowlistedEnvironment(),
            DIAGNOSTIC_DIR: this.directory,
            DIAGNOSTIC_NEW: created ? "yes" : "no",
          },
        },
      );
    } else if (stat.uid !== process.getuid?.() || (stat.mode & 0o077) !== 0)
      throw new Error("diagnostic_permissions");
    return true;
  }
  private owned(name: string) {
    const m = fileName.exec(name);
    return m && m[3] === this.sign(m[1] + "/" + m[2])
      ? { id: m[1], time: Number(m[2]) }
      : undefined;
  }
  async capture(checkId: string, screenshot: () => Promise<Buffer>, now = Date.now()) {
    if (!this.enabled) return;
    const id = z.uuid().parse(checkId);
    await this.ready(true);
    const files = await readdir(this.directory);
    if (files.some((f) => this.owned(f)?.id === id)) return;
    const bytes = await screenshot();
    const path = join(
      this.directory,
      "shot-" + id + "-" + now + "-" + this.sign(id + "/" + now) + ".png",
    );
    const out = await open(path, "wx", 0o600);
    try {
      await out.writeFile(bytes);
    } finally {
      await out.close();
    }
  }
  async expire(now = Date.now()) {
    if (!(await this.ready(false))) return;
    for (const entry of await readdir(this.directory, { withFileTypes: true })) {
      const owned = this.owned(entry.name);
      if (!owned || owned.time > now - lifetime || !entry.isFile()) continue;
      const path = join(this.directory, entry.name);
      try {
        const stat = await lstat(path);
        if (stat.isFile() && !stat.isSymbolicLink() && stat.nlink === 1) await unlink(path);
      } catch (e) {
        if ((e as NodeJS.ErrnoException).code !== "ENOENT") throw e;
      }
    }
  }
}
