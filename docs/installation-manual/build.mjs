// Builds Manual-Installation-B1Monitor.pdf from manual.md + manual.css.
// Usage: cd docs/installation-manual && npm install && node build.mjs
// Needs Chrome (CHROME_PATH or the default path). Chrome runs with its own --user-data-dir and only its PID is killed.
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { marked } from "marked";
import puppeteer from "puppeteer-core";

const here = path.dirname(fileURLToPath(import.meta.url));
const CHROME = process.env.CHROME_PATH || "C:/Program Files/Google/Chrome/Application/chrome.exe";
const OUT = path.join(here, "Manual-Installation-B1Monitor.pdf");
const HTML = path.join(here, "manual.generado.html"); // temporary, ignored by git

const body = marked.parse(fs.readFileSync(path.join(here, "manual.md"), "utf8"), { gfm: true });
fs.writeFileSync(HTML, `<!doctype html>\n<html lang="en"><head><meta charset="utf-8"><title>B1 Web Client Monitor - installation manual</title>\n<link rel="stylesheet" href="manual.css"></head>\n<body>\n${body}\n</body></html>\n`);

const ud = fs.mkdtempSync(path.join(os.tmpdir(), "chrome-manual-pdf-"));
const browser = await puppeteer.launch({ executablePath: CHROME, headless: true, userDataDir: ud, args: ["--no-first-run", "--disable-gpu"] });
const pid = browser.process().pid;
const footer = `<div style="font:8px 'Segoe UI',Arial,sans-serif;color:#5a6775;width:100%;padding:0 18mm;display:flex;justify-content:space-between">
  <span>Seidor B1 Web Client Monitor - installation manual</span>
  <span>Page <span class="pageNumber"></span> of <span class="totalPages"></span></span></div>`;
try {
  const page = await browser.newPage();
  await page.goto(pathToFileURL(HTML).href, { waitUntil: "load" });
  await page.evaluate(() => document.fonts.ready);
  await page.pdf({ path: OUT, format: "A4", printBackground: true, preferCSSPageSize: true, displayHeaderFooter: true, headerTemplate: "<span></span>", footerTemplate: footer });
  console.log("PDF:", OUT, fs.statSync(OUT).size, "bytes");
} finally {
  await browser.close().catch(() => {});
  try { process.kill(pid); } catch { /* already gone */ }
  fs.rmSync(ud, { recursive: true, force: true });
}
