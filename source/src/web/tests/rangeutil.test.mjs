import test from "node:test";
import assert from "node:assert/strict";
import { createRequire } from "node:module";
const R = createRequire(import.meta.url)("../webapp/lib/rangeutil.js");
const now = 1_800_000_000;

test("resolucion: rangos rápidos con ~400 puntos (como el backend)", () => {
  assert.equal(R.resolucion(now - 300, now, now, 400), 1);        // eventos
  assert.equal(R.resolucion(now - 3600, now, now, 400), 10);      // eventos (<=2 h)
  assert.equal(R.resolucion(now - 21600, now, now, 400), 60);     // agregado de 60 s
  assert.equal(R.resolucion(now - 86400, now, now, 540), 600);    // 24 h exactas: el agregado de 60 s ya no cubre el inicio (medido contra el backend)
  assert.equal(R.resolucion(now - 7200, now, now, 540), 60);      // 2 h exactas: pasa al camino agregado (medido)
  assert.equal(R.resolucion(now - 80000, now, now, 400), 300);    // 300 es múltiplo de 60, tier reciente
  assert.equal(R.resolucion(now - 604800, now, now, 400), 3600);
});
test("resolucion: ventana antigua sin tier de 60 s sube a 600 o 3600", () => {
  const from = now - 3 * 86400;
  assert.equal(R.resolucion(from, from + 3600 * 3, now, 400), 600);  // auto=30 → 60 purgado → 120 → 300 → 600
  assert.equal(R.resolucion(from, from + 86400, now, 400), 600);     // auto=300 → 600
});
test("maxPointsFor acota 120..900", () => {
  assert.equal(R.maxPointsFor(300), 120);
  assert.equal(R.maxPointsFor(1100), 400);
  assert.equal(R.maxPointsFor(9000), 900);
});
test("validarRango", () => {
  const ret = now - 7 * 86400;
  assert.equal(R.validarRango(now - 100, now - 200, now, ret).ok, false);       // desde>hasta
  assert.match(R.validarRango(ret - 5000, now - 10, now, ret).msg, /history/);  // fuera de retención
  assert.equal(R.validarRango(now - 30, now - 1, now, ret).ok, false);          // <1 min
  assert.equal(R.validarRango(now + 100, now + 900, now, ret).ok, false);       // futuro
  const ok = R.validarRango(now - 3600, now + 500, now, ret);
  assert.ok(ok.ok && ok.to === now);                                             // «hasta» se recorta a ahora
});
test("zoomEnPuntero mantiene el punto bajo el puntero y respeta límites", () => {
  const v = { from: now - 1000, to: now - 200 };
  const z = R.zoomEnPuntero(v, 0.5, 0.25, now - 86400, now);
  assert.ok(Math.abs((z.to - z.from) - 400) < 1e-6);
  assert.ok(Math.abs((z.from + 400 * 0.25) - (v.from + 800 * 0.25)) < 1e-6);     // pivote fijo
  const out = R.zoomEnPuntero(v, 1000, 0.5, now - 3600, now);                     // alejar: tope = histórico
  assert.deepEqual(out, { from: now - 3600, to: now });
  const near = R.zoomEnPuntero({ from: now - 20, to: now }, 0.0001, 1, now - 3600, now);
  assert.equal(near.to - near.from, 10);                                          // mínimo 10 s
  const edge = R.zoomEnPuntero({ from: now - 100, to: now }, 3, 1, now - 3600, now);
  assert.equal(edge.to, now);                                                     // no pasa de «ahora»
});
test("factorRueda: arriba acerca, abajo aleja", () => {
  assert.ok(R.factorRueda(-100, 0) < 1);
  assert.ok(R.factorRueda(100, 0) > 1);
  assert.ok(R.factorRueda(3, 1) > 1);
});
test("textos", () => {
  assert.equal(R.textoRes(600), "10 min");
  assert.equal(R.textoDur(300), "5 min");
  assert.equal(R.textoDur(604800), "7 days");
});

test("textoVentana y textoPuntos", () => {
  assert.equal(R.textoVentana(300), "Window: 5 min");
  assert.equal(R.textoVentana(604800), "Window: 7 days");
  assert.equal(R.textoVentana(5400), "Window: 1.5 h");
  assert.equal(R.textoPuntos(10), "1 point = 10 s");
  assert.equal(R.textoPuntos(1200), "1 point = 20 min");
});
