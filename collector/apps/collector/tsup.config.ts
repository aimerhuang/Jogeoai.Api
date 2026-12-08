import { defineConfig } from "tsup";

export default defineConfig({
  clean: true,
  entry: [
    "src/main.ts",
    "src/pool.ts",
    "src/app-collect.ts",
    "src/login.ts",
    "src/android-web-activate.ts",
    "src/android-web-serve.ts",
    "src/android-web-survey.ts",
  ],
  format: ["esm"],
  // The App node loads the host's installed client when it creates an Appium session.
  external: ["webdriverio"],
  noExternal: [/^@aivc\//],
  outDir: "dist",
  target: "node24",
});
