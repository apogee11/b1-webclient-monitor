How to edit and rebuild the manual:
1. Edit only `manual.md` (Markdown; inline HTML is fine for figures). Screenshots live in `img-en/`; styles in `manual.css`.
2. First time only: open a console in this folder and run `npm install`.
3. Rebuild: `node build.mjs` (needs Chrome; other path: set `CHROME_PATH`).
4. Output: `Manual-Installation-B1Monitor.pdf` (committed). `manual.generado.html` is a temporary file, ignored by git.
5. There is no other source: do not edit the PDF or the generated HTML.

Screenshots are window captures of the real installers, taken with test values (temporary folders, ports 18899/18901) and removed with the uninstallers afterwards.
