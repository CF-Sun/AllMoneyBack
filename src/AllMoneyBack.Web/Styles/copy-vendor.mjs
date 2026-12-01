import { copyFileSync, mkdirSync } from "node:fs";
mkdirSync("../wwwroot/lib/chart.js", { recursive: true });
copyFileSync("node_modules/chart.js/dist/chart.umd.js", "../wwwroot/lib/chart.js/chart.umd.js");
copyFileSync("node_modules/chart.js/LICENSE.md", "../wwwroot/lib/chart.js/LICENSE.md");
