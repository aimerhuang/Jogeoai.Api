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
      expect(baseline.budget.webDriverCommands).toBe(2946);
      expect(optimized.budget.webDriverCommands).toBeLessThanOrEqual(1178);
    }
  },
);
