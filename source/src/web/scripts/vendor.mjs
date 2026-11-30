// Copia las librerias de terceros que se cargan como script global (ui5 serve no reescribe imports de npm).
import { copyFileSync, mkdirSync, existsSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const jobs = [
	["node_modules/uplot/dist/uPlot.iife.min.js", "webapp/lib/vendor/uPlot.iife.min.js"],
	["node_modules/uplot/dist/uPlot.min.css", "webapp/css/vendor/uPlot.min.css"],
];
for (const [from, to] of jobs) {
	const src = join(root, from);
	if (!existsSync(src)) {
		console.error("vendor: falta " + from + " (ejecuta npm install)");
		process.exit(1);
	}
	mkdirSync(dirname(join(root, to)), { recursive: true });
	copyFileSync(src, join(root, to));
	console.log("vendor: " + to);
}
