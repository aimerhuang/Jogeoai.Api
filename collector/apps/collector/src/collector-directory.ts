import { fileURLToPath } from "node:url";

// Both src/ and the bundled dist/ are directly below the collector package.
export const collectorDirectory = fileURLToPath(new URL("../", import.meta.url));
