import { numero } from './diagnostico.js';

export const $ = id => document.getElementById(id);
const clave = document.querySelector('meta[name=clave]').content;

// ---------- Utilidades ----------

export function h(tag, props, ...hijos) {
  const e = Object.assign(document.createElement(tag), props);
  e.append(...hijos.filter(x => x !== null && x !== undefined));
  return e;
}

export function mostrarError(id, texto) {
  $(id).textContent = texto || '';
  $(id).hidden = !texto;
}

export async function pedir(ruta, params = {}, signal, method = 'GET', cuerpo) {
  let r;
  try {
    r = await fetch(`/api/${ruta}?${new URLSearchParams(params)}`, { method, headers: { 'X-Clave': clave }, signal, body: cuerpo && JSON.stringify(cuerpo) });
  } catch (e) {
    if (e.name === 'AbortError') throw e;
    throw new Error('La aplicación está detenida. Abre DiagnosticoRed.exe y recarga esta página.');
  }
  if (r.status === 403 && Date.now() - (sessionStorage.getItem('recarga') || 0) > 10000) {
    // La aplicación se reinició y su clave cambió: basta con recargar.
    sessionStorage.setItem('recarga', Date.now());
    location.reload();
  }
  if (!r.ok) throw new Error((await r.json()).error);
  return r;
}
export const json = async (ruta, params) => (await pedir(ruta, params)).json();

// Lee una respuesta que llega línea a línea.
export async function leer(ruta, params, signal, alLlegar) {
  const lector = (await pedir(ruta, params, signal)).body.pipeThrough(new TextDecoderStream()).getReader();
  let resto = '';
  for (;;) {
    let trozo;
    try { trozo = await lector.read(); }
    catch (e) {
      if (e.name === 'AbortError') throw e;
      throw new Error('Se perdió la comunicación con la aplicación.');
    }
    if (trozo.done) return;
    const lineas = (resto + trozo.value).split('\n');
    resto = lineas.pop();
    for (const l of lineas) {
      const dato = JSON.parse(l);
      if (dato.error) throw new Error(dato.error);
      alLlegar(dato);
    }
  }
}

export function datos(id, pares) {
  $(id).replaceChildren(...pares.map(([k, v]) => h('div', {}, h('dt', {}, k), h('dd', {}, v))));
}

// Pregunta dentro de la página. Devuelve el texto escrito (o true si no se pide ninguno); null si se cancela.
export function preguntar({ titulo, texto = '', valor, aceptar, peligro = false }) {
  const d = $('dialogo'), campo = $('dialogo-valor'), pideTexto = valor !== undefined;
  $('dialogo-titulo').textContent = titulo;
  $('dialogo-texto').textContent = texto;
  $('dialogo-texto').hidden = !texto;
  campo.hidden = !pideTexto;
  campo.value = valor ?? '';
  $('dialogo-aceptar').textContent = aceptar;
  $('dialogo-aceptar').className = peligro ? 'peligro' : 'principal';
  $('dialogo-cancelar').onclick = () => d.close();
  d.returnValue = '';
  d.showModal();
  if (pideTexto) campo.select(); else $('dialogo-cancelar').focus();
  return new Promise(listo => { d.onclose = () => listo(d.returnValue !== 'si' ? null : pideTexto ? campo.value : true); });
}

// ---------- Gráfica de línea ----------

const SVG = 'http://www.w3.org/2000/svg';
function s(tag, attrs, texto) {
  const e = document.createElementNS(SVG, tag);
  for (const k in attrs) e.setAttribute(k, attrs[k]);
  if (texto) e.textContent = texto;
  return e;
}

function tope(max) {
  const base = 10 ** Math.floor(Math.log10(max));
  return [1, 2, 4, 5, 10].map(m => m * base).find(v => v >= max);
}

/**
 * puntos: [{x, y, etiqueta}], con y = null cuando no hubo respuesta.
 * extra: { franjas: [{desde, hasta, color}], salto: distancia que corta la línea, limite: línea horizontal }
 */
export function crearGrafica(caja, { vacio, unidad, minimo, ejeX, marcas }) {
  let puntos = [], rango = [0, 1], raton = null, extra = {};

  function pintar() {
    if (!puntos.length && !extra.franjas?.length) { caja.replaceChildren(h('div', { className: 'vacia' }, vacio)); return; }
    const w = caja.clientWidth, alto = caja.clientHeight;
    if (!w) return; // en una sección oculta; se dibuja al mostrarla
    const m = { l: 44, r: 12, t: 12, b: 24 };
    const max = tope(Math.max(minimo, ...puntos.map(p => p.y ?? 0)));
    const X = x => m.l + (x - rango[0]) / (rango[1] - rango[0]) * (w - m.l - m.r);
    const Y = y => alto - m.b - y / max * (alto - m.t - m.b);
    const svg = s('svg', { viewBox: `0 0 ${w} ${alto}`, role: 'img', 'aria-label': `Gráfica en ${unidad}` });

    for (const f of extra.franjas || []) {
      // Un corte breve en un mes entero ocuparía menos de un píxel.
      const ancho = Math.max(2, X(f.hasta) - X(f.desde));
      svg.append(s('rect', { x: Math.min(X(f.desde), w - m.r - ancho), y: m.t, width: ancho, height: alto - m.t - m.b, fill: f.color, opacity: ancho > 6 ? .35 : .9 }));
    }
    for (const v of [0, max / 2, max]) {
      svg.append(s('line', { x1: m.l, x2: w - m.r, y1: Y(v), y2: Y(v), stroke: v ? 'var(--linea)' : 'var(--eje)' }));
      svg.append(s('text', { x: m.l - 8, y: Y(v) + 4, 'text-anchor': 'end' }, numero(v, 1)));
    }
    if (extra.limite && extra.limite <= max)
      svg.append(s('line', { x1: m.l, x2: w - m.r, y1: Y(extra.limite), y2: Y(extra.limite), stroke: 'var(--tinta2)', 'stroke-dasharray': '4 4' }));
    const eje = marcas ? marcas(rango) : rango.map(x => ({ x, texto: ejeX(x) }));
    eje.forEach(e => svg.append(s('text', { x: X(e.x), y: alto - 5, 'text-anchor': X(e.x) < m.l + 20 ? 'start' : X(e.x) > w - m.r - 20 ? 'end' : 'middle' }, e.texto)));

    // La línea se corta donde no hubo respuesta.
    let d = '', sigue = false, tramo = [];
    const relleno = () => {
      if (tramo.length > 1) svg.append(s('path', { d: `M${tramo[0][0]} ${Y(0)}L${tramo.map(t => t.join(' ')).join('L')}L${tramo.at(-1)[0]} ${Y(0)}Z`, fill: 'var(--serie)', opacity: .1 }));
      tramo = [];
    };
    puntos.forEach((p, i) => {
      if (p.y === null) {
        svg.append(s('line', { x1: X(p.x), x2: X(p.x), y1: m.t, y2: Y(0), stroke: 'var(--mal)', 'stroke-width': 2 }));
        sigue = false;
        return;
      }
      if (extra.salto && i && p.x - puntos[i - 1].x > extra.salto) sigue = false;
      const aislado = i === puntos.length - 1 || puntos[i + 1].y === null || (extra.salto && puntos[i + 1].x - p.x > extra.salto);
      const punto = [X(p.x).toFixed(1), Y(p.y).toFixed(1)];
      if (!sigue) relleno();
      tramo.push(punto);
      d += `${sigue ? 'L' : 'M'}${punto.join(' ')}`;
      if (!sigue && aislado)
        svg.append(s('circle', { cx: X(p.x), cy: Y(p.y), r: 2.5, fill: 'var(--serie)' }));
      sigue = true;
    });
    relleno();
    svg.append(s('path', { d, fill: 'none', stroke: 'var(--serie)', 'stroke-width': 2, 'stroke-linejoin': 'round', 'stroke-linecap': 'round' }));
    const hijos = [svg];

    if (raton !== null && puntos.length) {
      const p = puntos.reduce((a, b) => Math.abs(X(b.x) - raton) < Math.abs(X(a.x) - raton) ? b : a);
      svg.append(s('line', { x1: X(p.x), x2: X(p.x), y1: m.t, y2: Y(0), stroke: 'var(--tinta2)' }));
      if (p.y !== null) svg.append(s('circle', { cx: X(p.x), cy: Y(p.y), r: 4.5, fill: 'var(--serie)', stroke: 'var(--panel)', 'stroke-width': 2 }));
      const globo = h('div', { className: 'globo' }, p.etiqueta);
      if (X(p.x) > w / 2) globo.style.right = `${w - X(p.x) + 8}px`; else globo.style.left = `${X(p.x) + 8}px`;
      hijos.push(globo);
    }
    caja.replaceChildren(...hijos);
  }

  caja.addEventListener('pointermove', e => { raton = e.clientX - caja.getBoundingClientRect().left; pintar(); });
  caja.addEventListener('pointerleave', () => { raton = null; pintar(); });
  new ResizeObserver(pintar).observe(caja);
  return (p, r, e = {}) => { puntos = p; rango = r; extra = e; pintar(); };
}
