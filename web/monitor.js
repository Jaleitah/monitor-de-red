// Panel de vigilancia: estado en vivo, disponibilidad, incidentes, exportación e informe.
import { $, h, json, pedir, datos, mostrarError, crearGrafica, preguntar } from './comun.js';
import { ms, numero } from './diagnostico.js';

const TIPO = { caida: 'Caída', latencia: 'Latencia alta', perdida: 'Pérdida de datos' };
const ORIGEN = { proveedor: 'Proveedor', local: 'Red local', equipo: 'Este equipo', desconocido: 'Sin determinar' };
const COLOR = i => i.kind !== 'caida' ? 'var(--aviso)' : i.origin === 'local' || i.origin === 'equipo' ? 'var(--tinta2)' : 'var(--mal)';
const PRIMEROS = 15;

let red = null, ahora = null, registro = null, anterior = '', todos = false;

const fecha = t => new Date(t).toLocaleString('es', { dateStyle: 'short', timeStyle: 'medium' });
const horas = () => Number($('periodo').value);

export function duracion(segundos) {
  const t = Math.round(segundos);
  if (t < 60) return `${t} s`;
  if (t < 3600) return `${Math.floor(t / 60)} min ${t % 60} s`;
  if (t < 86400) return `${Math.floor(t / 3600)} h ${Math.floor(t % 3600 / 60)} min`;
  return `${Math.floor(t / 86400)} d ${Math.floor(t % 86400 / 3600)} h`;
}

// Se trunca en lugar de redondear: con un solo corte nunca debe leerse «100 %».
export const porcentaje = v => v === null ? '—' : `${(Math.floor(v * 1000) / 1000).toLocaleString('es', { maximumFractionDigits: 3 })} %`;

const grafica = crearGrafica($('graf-monitor'), {
  vacio: 'Aún no hay datos de este periodo. El primer punto aparece al completar un minuto.',
  unidad: 'milisegundos', minimo: 50,
  marcas: ([desde, hasta]) => {
    // Marcas en horas o días redondos, según lo que quepa.
    const cabe = Math.max(2, Math.floor($('graf-monitor').clientWidth / 110)), HORA = 3600e3;
    const cada = [HORA / 6, HORA / 4, HORA / 2, HORA, 3 * HORA, 6 * HORA, 12 * HORA, 24 * HORA, 48 * HORA, 120 * HORA, 240 * HORA, 480 * HORA].find(p => (hasta - desde) / p <= cabe) || 720 * HORA;
    const dias = cada >= 24 * HORA, huso = new Date(hasta).getTimezoneOffset() * 60000, marcas = [];
    for (let x = Math.ceil((desde - huso) / cada) * cada + huso; x <= hasta; x += cada)
      marcas.push({ x, texto: new Date(x).toLocaleString('es', dias ? { day: 'numeric', month: 'short' } : { hour: '2-digit', minute: '2-digit' }) });
    return marcas;
  }
});

// ---------- Estado en vivo ----------

function pintarEstado() {
  const { last, open, paused, names, network, started, error } = ahora;
  const seg = last ? Math.max(0, Math.round((Date.now() - last.time) / 1000)) : 0;
  let nivel = 'ok', titulo = 'Internet funciona';
  if (open) {
    nivel = open.kind === 'caida' ? 'bad' : 'warn';
    titulo = open.kind === 'caida' ? 'Caída de internet' : TIPO[open.kind];
    titulo += ` desde hace ${duracion((Date.now() - open.start) / 1000)}`;
  } else if (paused) { nivel = 'pausa'; titulo = 'En pausa durante el test de velocidad'; }
  else if (!last) { nivel = 'pausa'; titulo = 'Iniciando la vigilancia'; }
  else if (!last.ok) { nivel = 'warn'; titulo = 'Comprobando un posible corte'; }

  document.body.dataset.nivel = nivel;
  $('estado-titulo').textContent = titulo;
  const partes = [];
  if (open) partes.push(`Causa probable: ${ORIGEN[open.origin].toLowerCase()}`);
  partes.push(`${network ? `${names[network]}, vigilada` : 'Vigilando'} desde el ${fecha(started).slice(0, -3)}`);
  if (last?.ok && last.gateway === null && !last.arp) partes.push('El router no responde: si hay un corte, no se podrá saber si es del proveedor o de la red local');
  $('estado-detalle').textContent = `${partes.join('. ')}.`;
  datos('estado-datos', last ? [
    ['Internet', last.ok ? ms(last.ms) : 'Sin respuesta'],
    ['Router', last.gateway !== null ? ms(last.gateway) : last.arp ? 'Responde' : 'Sin respuesta'],
    ['Comprobado', `hace ${seg} s`]
  ] : []);
  $('mini-titulo').textContent = open ? TIPO[open.kind] : paused ? 'Vigilancia en pausa' : titulo;
  $('mini-dato').textContent = network ? names[network] : '';
  document.title = open ? `(!) ${TIPO[open.kind]}` : 'Monitor de red';
  mostrarError('error-monitor', error && `No se pueden guardar los datos: ${error}`);
}

function pintarRedes() {
  const opciones = Object.entries(ahora.names);
  if (!red || !ahora.names[red]) red = ahora.network || opciones[0]?.[0] || null;
  $('red').replaceChildren(...opciones.map(([value, nombre]) => h('option', { value, selected: value === red }, nombre + (value === ahora.network ? ' (actual)' : ''))));
  $('criterio').textContent = `Cada ${ahora.interval} s se comprueban el router y ${ahora.targets.join(', ')}. ` +
    `Hay caída cuando ningún destino responde dos veces seguidas; latencia alta cuando la mediana de un minuto supera ${numero(ahora.highMs)} ms; ` +
    `y pérdida cuando falta el ${numero(ahora.highLoss)} % de las respuestas en 5 minutos. Si el router responde y ningún destino lo hace, la causa apunta al proveedor.`;
}

// ---------- Periodo elegido ----------

function pintarRegistro() {
  const { summary: r, points, incidents, from, to, bucket } = registro;
  datos('resumen-monitor', [
    ['Disponibilidad del proveedor', porcentaje(r.availability)],
    ['Caídas del proveedor', numero(r.outages)],
    ['Tiempo sin servicio', r.outageSeconds ? duracion(r.outageSeconds) : '0 s'],
    ['Latencia mediana', ms(r.median)],
    ['El 5 % peor supera', ms(r.p95)],
    ['Pérdida de datos', r.loss === null ? '—' : `${numero(r.loss, 2)} %`],
    ['Tiempo vigilado', r.watched ? duracion(r.watched) : '—']
  ]);
  const notas = [];
  if (r.own) notas.push(`${r.own === 1 ? 'Hubo 1 corte' : `Hubo ${r.own} cortes`} de la red local o de este equipo (${duracion(r.ownSeconds)}), que no se ${r.own === 1 ? 'cuenta' : 'cuentan'} contra el proveedor.`);
  if (r.unknown) notas.push(`${r.unknown === 1 ? '1 corte' : `${r.unknown} cortes`} sin causa clara (${duracion(r.unknownSeconds)}) porque no se pudo comprobar el router. Sí ${r.unknown === 1 ? 'resta' : 'restan'} disponibilidad.`);
  const cobertura = r.watched / ((to - from) / 1000);
  if (r.watched && cobertura < 0.9) notas.push(`Se ha vigilado ${cobertura < 0.01 ? 'menos del 1' : `el ${numero(100 * cobertura)}`} % del periodo; los huecos no cuentan como caídas ni como servicio.`);
  $('notas-monitor').textContent = notas.join(' ');

  grafica(points.filter(p => p.ms !== null).map(p => ({
    x: p.t, y: p.ms, etiqueta: `${fecha(p.t).slice(0, -3)}: ${ms(p.ms)}, pico ${ms(p.max)}${p.loss ? `, ${numero(p.loss, 1)} % perdido` : ''}`
  })), [from, to], {
    franjas: incidents.map(i => ({ desde: Math.max(from, i.start), hasta: i.end, color: COLOR(i) })),
    salto: Math.max(3, bucket * 2.5) * 60000, limite: ahora.highMs
  });
  pintarIncidentes();
}

function pintarIncidentes() {
  const lista = registro.incidents, visibles = todos ? lista : lista.slice(0, PRIMEROS);
  $('tabla-incidentes').hidden = !lista.length;
  $('sin-incidentes').hidden = lista.length > 0;
  $('sin-incidentes').textContent = registro.summary.watched ? 'Sin incidentes en este periodo.' : 'Todavía no hay datos de esta red en el periodo elegido.';
  $('ver-todos').hidden = lista.length <= PRIMEROS;
  $('ver-todos').textContent = todos ? 'Ver menos' : `Ver los ${lista.length} incidentes`;
  $('tabla-incidentes').querySelector('tbody').replaceChildren(...visibles.map(i => h('tr', {},
    h('td', {}, fecha(i.start)),
    h('td', {}, i.open ? 'En curso' : `${duracion((i.end - i.start) / 1000)}${i.truncated ? ' o más' : ''}`),
    h('td', {}, marca(COLOR(i)), TIPO[i.kind]), h('td', {}, ORIGEN[i.origin]),
    h('td', { className: 'num' }, i.kind === 'caida' ? '—' : ms(i.worstMs)), h('td', { className: 'num' }, i.kind === 'caida' ? '—' : `${numero(i.worstLoss, 1)} %`))));
}

function marca(color) {
  const e = h('span', { className: 'marca' });
  e.style.background = color;
  return e;
}

async function cargarRegistro() {
  if (!red) return;
  registro = await json('registro', { red, horas: horas() });
  pintarRegistro();
}

let ultimaCarga = 0;
async function refrescar(forzar) {
  try {
    ahora = await json('monitor');
    pintarEstado();
    // La lista solo se reconstruye si cambia, para no cerrar el desplegable mientras se usa.
    const firma = JSON.stringify([ahora.names, ahora.network, ahora.open?.start, ahora.open?.origin]);
    const cambia = firma !== anterior;
    if (cambia) { anterior = firma; pintarRedes(); }
    if (forzar === true || cambia || ahora.open || Date.now() - ultimaCarga > 30000) { ultimaCarga = Date.now(); await cargarRegistro(); }
  } catch (e) {
    document.body.dataset.nivel = 'bad';
    $('estado-titulo').textContent = $('mini-titulo').textContent = 'La vigilancia está detenida';
    $('mini-dato').textContent = '';
    datos('estado-datos', []);
    $('estado-detalle').textContent = e.message;
    document.title = '(!) Vigilancia detenida';
  }
}

// ---------- Controles ----------

$('red').onchange = () => { red = $('red').value; todos = false; refrescar(true); };
$('periodo').onchange = () => { localStorage.setItem('periodo', $('periodo').value); todos = false; refrescar(true); };
$('ver-todos').onclick = () => { todos = !todos; pintarIncidentes(); };

$('renombrar').onclick = async () => {
  if (!red) return;
  const elegida = red;
  const nombre = await preguntar({ titulo: 'Nombre de la red', texto: 'Aparecerá en el panel y en el informe. Por ejemplo, «Sede Centro».', valor: ahora.names[red], aceptar: 'Guardar' });
  if (nombre === null) return;
  try { await pedir('nombrar', { red: elegida, nombre }, undefined, 'POST'); mostrarError('error-accion', ''); refrescar(true); }
  catch (e) { mostrarError('error-accion', e.message); }
};

$('exportar').onclick = () => {
  if (!registro) return;
  const numeroCsv = v => v === null ? '' : String(v).replace('.', ',');
  const filas = [['Inicio', 'Fin', 'Duración (s)', 'Tipo', 'Causa probable', 'Peor latencia (ms)', 'Pérdida máxima (%)', 'Observaciones'],
    ...registro.incidents.map(i => [fecha(i.start), i.open ? '' : fecha(i.end), Math.round((i.end - i.start) / 1000), TIPO[i.kind], ORIGEN[i.origin],
      i.kind === 'caida' ? '' : numeroCsv(i.worstMs), i.kind === 'caida' ? '' : numeroCsv(i.worstLoss),
      i.open ? 'En curso' : i.truncated ? 'La vigilancia se interrumpió antes del final' : ''])];
  // Punto y coma y marca BOM: así Excel en español lo abre bien con doble clic.
  const texto = '\ufeff' + filas.map(f => f.map(c => `"${String(c).replaceAll('"', '""')}"`).join(';')).join('\r\n');
  const enlace = h('a', { href: URL.createObjectURL(new Blob([texto], { type: 'text/csv' })), download: `incidentes-${new Date().toISOString().slice(0, 10)}.csv` });
  enlace.click();
  setTimeout(() => URL.revokeObjectURL(enlace.href), 1000);
};

$('informe').onclick = () => print();
addEventListener('beforeprint', () => {
  if (!registro) return;
  $('informe-datos').textContent = `Red: ${ahora.names[red]}. Periodo: del ${fecha(registro.from)} al ${fecha(registro.to)}.`;
  todos = true;
  if ($('vigilancia').hidden) { location.hash = '#/vigilancia'; $('vigilancia').hidden = false; }
  pintarRegistro();
});
addEventListener('afterprint', () => { todos = false; if (registro) pintarIncidentes(); });

$('periodo').value = localStorage.getItem('periodo') || '24';
if (!$('periodo').value) $('periodo').value = '24';
refrescar(true);
setInterval(() => { if (!document.hidden) refrescar(); }, 5000);
document.addEventListener('visibilitychange', () => { if (!document.hidden) refrescar(); });
