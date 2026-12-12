import { expect, it } from "vitest";
import { allAppReadOptions, runAppBudget } from "./bench-app-budget.ts";

it.each([
  { links: 0, missingLink: false },
  { links: 10, missingLink: false },
  { links: 28, missingLink: false },
  { links: 2, missingLink: true },
])(
  "preserves the record for $links required links (missing=$missingLink)",
  async ({ links, missingLink }) => {
    const baseline = await runAppBudget(links, {}, missingLink);
    const optimized = await runAppBudget(links, allAppReadOptions, missingLink);
    const withoutTimes = (record: typeof baseline.record) =>
      Object.fromEntries(
        Object.entries(record).filter(
          ([key]) =>
            !["leasedAt", "startedAt", "sentAt", "completedAt", "finishedAt"].includes(key),
        ),
      );
    expect(withoutTimes(optimized.record)).toEqual(withoutTimes(baseline.record));
    expect(baseline.budget.commands.activateApp).toBe(2);
    expect(optimized.budget.commands.activateApp).toBe(1);
    if (links === 28) {
      // 2946 at W0/W1 (public export c577b9a, d0c02d8). The external browser tab handling of
      // public export 5c5ea3d added 85 `getCurrentPackage` reads and nothing else (every other
      // command count is unchanged): `linkHealth` reads the foreground once more before the
      // blocker check when a guard is present (2 per link, default reads only: 56),
      // `unexpectedSource` in each link's `leave` (28) and the foreground check after
      // `openSourcePanel` (1). The same change took the optimized count from 1156 to 1185 (+29:
      // the 28 `unexpectedSource` reads and the one after `openSourcePanel`; the optimized path
      // skips the second `linkHealth` read). Those foreground checks guard against leaving the
      // App for an external browser tab, so the budget was raised from 1178 to exactly 1185
      // with the user's approval (2026-12-12, task 12-12-app-idle-dispatch-collector). Any
      // further increase needs its own explanation; do not raise this bound to make a test pass.
      expect(baseline.budget.webDriverCommands).toBe(3031);
      expect(optimized.budget.webDriverCommands).toBeLessThanOrEqual(1185);
    }
  },
);
