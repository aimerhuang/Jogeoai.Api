import { defineConfig } from "tsup";

export default defineConfig({
  clean: true,
  // Entries that resolve nothing relative to their own source file. `pool.ts` (starts
  // `main.ts` through tsx) and `app-collect.ts` (Appium home, default bindings file) do and
  // keep running from source.
  entry: [
    "src/main.ts",
    "src/login.ts",
    "src/android-web-activate.ts",
    "src/android-web-serve.ts",
    "src/android-web-survey.ts",
  ],
  format: ["esm"],
  noExternal: [/^@aivc\//],
  outDir: "dist",
  target: "node24",
});
