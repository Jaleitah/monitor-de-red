// Panel de vigilancia: estado en vivo, disponibilidad, incidentes, exportación e informe.
import { $, h, json, pedir, datos, mostrarError, crearGrafica, preguntar } from './comun.js';
import { ms, numero } from './diagnostico.js';

const TIPO = { caida: 'Caída', latencia: 'Latencia alta', perdida: 'Pérdida de datos', dns: 'Fallo de DNS' };
const ORIGEN = { proveedor: 'Proveedor', local: 'Red local', equipo: 'Este equipo', desconocido: 'Sin determinar', dns: 'Servidor DNS' };
const COLOR = i => i.kind !== 'caida' ? 'var(--aviso)' : i.origin === 'local' || i.origin === 'equipo' ? 'var(--tinta2)' : 'var(--mal)';
const PRIMEROS = 15;

let red = null, ahora = null, registro = null, anterior = '', todos = false;

const fecha = t => new Date(t).toLocaleString('es', { dateStyle: 'short', timeStyle: 'medium' });
// El periodo es un número de horas o un mes con el formato AAAA-MM.
const mes = () => $('periodo').value.includes('-') ? $('periodo').value : null;
const nombreMes = m => new Date(`${m}-01T00:00`).toLocaleString('es', { month: 'long', year: 'numeric' });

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
  if (open?.kind === 'dns') partes.push(`Hay conexión, pero las páginas no abren porque no contesta el servidor DNS (${open.detail})`);
  else if (open) partes.push(`Causa probable: ${ORIGEN[open.origin].toLowerCase()}`);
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

  const elegido = localStorage.getItem('periodo') || '24';
  $('meses').replaceChildren(...ahora.months.map(m => h('option', { value: m }, nombreMes(m))));
  $('periodo').value = elegido;
  if (!$('periodo').value) $('periodo').value = '24';
  $('editar-contrato').hidden = !red;

  $('criterio').textContent = `Cada ${ahora.interval} s se comprueban el router y ${ahora.targets.join(', ')}. ` +
    `Hay caída cuando ningún destino responde dos veces seguidas; latencia alta cuando la mediana de un minuto supera ${numero(ahora.highMs)} ms; ` +
    `y pérdida cuando falta el ${numero(ahora.highLoss)} % de las respuestas en 5 minutos. Si el router responde y ningún destino lo hace, la causa apunta al proveedor. ` +
    'Hay fallo de DNS cuando existe conexión pero ningún servidor DNS del equipo resuelve nombres.';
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
  if (r.dns) notas.push(`${r.dns === 1 ? 'Hubo 1 fallo' : `Hubo ${r.dns} fallos`} de DNS (${duracion(r.dnsSeconds)}): había conexión, pero las páginas no abrían. No ${r.dns === 1 ? 'resta' : 'restan'} disponibilidad.`);
  if (incidents.some(i => i.start < from || i.end > to)) notas.push('De los incidentes que empiezan antes o acaban después del periodo solo se cuenta la parte que cae dentro.');
  const cobertura = r.watched / ((to - from) / 1000);
  if (r.watched && cobertura < 0.9) notas.push(`Se ha vigilado ${cobertura < 0.01 ? 'menos del 1' : `el ${numero(100 * cobertura)}`} % del periodo; los huecos no cuentan como caídas ni como servicio.`);
  $('notas-monitor').textContent = notas.join(' ');
  pintarContrato(r, cobertura);

  grafica(points.filter(p => p.ms !== null).map(p => ({
    x: p.t, y: p.ms, etiqueta: `${fecha(p.t).slice(0, -3)}: ${ms(p.ms)}, pico ${ms(p.max)}${p.loss ? `, ${numero(p.loss, 1)} % perdido` : ''}`
  })), [from, to], {
    franjas: incidents.map(i => ({ desde: Math.max(from, i.start), hasta: Math.min(to, i.end), color: COLOR(i) })),
    salto: Math.max(3, bucket * 2.5) * 60000, limite: ahora.highMs
  });
  pintarIncidentes();
}

function pintarContrato(r, cobertura) {
  $('contrato').hidden = !mes();
  if (!mes()) return;
  const c = ahora.contracts[red], prometida = c?.disponibilidad ?? null;
  const [a, m] = mes().split('-').map(Number), fin = new Date(a, m, 1);
  // El límite se calcula sobre el mes completo.
  const permitido = prometida === null ? null : (1 - prometida / 100) * (fin - new Date(a, m - 1, 1)) / 1000;
  const vigilado = porcentaje(Math.floor(1000 * Math.min(1, cobertura)) / 10);
  let texto;
  if (permitido === null) texto = 'Escribe la disponibilidad prometida en «Datos del contrato» para compararla con lo medido.';
  else if (!r.watched) texto = 'No hay datos de esta red en el mes elegido.';
  else if (r.outageSeconds > permitido) texto = `No cumple: el proveedor acumuló ${duracion(r.outageSeconds)} sin servicio, ${duracion(r.outageSeconds - permitido)} más de lo permitido.`;
  else if (r.outageSeconds + r.unknownSeconds > permitido) texto = `Podría no cumplir: superaría el límite si los cortes sin causa clara (${duracion(r.unknownSeconds)}) fueran del proveedor.`;
  else if (cobertura < 0.95) texto = `No supera el límite en lo registrado, pero solo se vigiló el ${vigilado} del periodo. No basta para asegurar que cumple.`;
  else texto = fin > Date.now() ? 'Por ahora está dentro de lo permitido.' : 'Cumple: el tiempo sin servicio está dentro de lo permitido.';
  $('contrato-veredicto').textContent = texto;
  $('contrato-nota').hidden = permitido === null;
  datos('contrato-datos', [
    ...(c?.proveedor ? [['Proveedor', c.proveedor]] : []), ...(c?.numero ? [['Contrato', c.numero]] : []),
    ...(permitido === null ? [] : [['Prometida', porcentaje(prometida)], ['Medida', porcentaje(r.availability)],
      ['Corte permitido al mes', duracion(permitido)], ['Corte del proveedor', duracion(r.outageSeconds)], ['Periodo vigilado', r.watched ? vigilado : '—']])
  ]);
}

// ---------- Incidentes, con su ruta y sus notas ----------

const salto = s => `el salto ${s.n} (${s.ip}${s.n === 1 ? ', el router' : ''})`;

function resumenRuta({ route, normal }) {
  if (!route) return '';
  const u = route.saltos.at(-1), n = normal?.saltos.at(-1);
  let texto = route.llega ? `Al medir la ruta se llegaba a ${route.destino} en el salto ${u.n} (${ms(u.ms)})`
    : u ? `La ruta a ${route.destino} respondía solo hasta ${salto(u)}` : `En la ruta a ${route.destino} no respondió ningún salto`;
  if (normal) texto += normal.llega ? `; en condiciones normales se llega en el salto ${n.n} (${ms(n.ms)})`
    : n ? `; en condiciones normales responde hasta ${salto(n)}` : '; en condiciones normales tampoco responde ninguno';
  return `${texto}.`;
}

const resumenNota = n => n ? [n.ticket && `Ticket: ${n.ticket}`, n.contacto && `Contacto: ${n.contacto}`, n.texto].filter(Boolean).join('\n') : '';

function pintarIncidentes() {
  const lista = registro.incidents, visibles = todos ? lista : lista.slice(0, PRIMEROS);
  $('tabla-incidentes').hidden = !lista.length;
  $('sin-incidentes').hidden = lista.length > 0;
  $('sin-incidentes').textContent = registro.summary.watched ? 'Sin incidentes en este periodo.' : 'Todavía no hay datos de esta red en el periodo elegido.';
  $('ver-todos').hidden = lista.length <= PRIMEROS;
  $('ver-todos').textContent = todos ? 'Ver menos' : `Ver los ${lista.length} incidentes`;
  // Al redibujar se conserva el botón que tenía el foco.
  const foco = document.activeElement?.dataset.incidente;
  $('tabla-incidentes').querySelector('tbody').replaceChildren(...visibles.flatMap(filas));
  if (foco) document.querySelector(`[data-incidente="${CSS.escape(foco)}"]`)?.focus({ preventScroll: true });
}

function filas(i) {
  const lento = i.kind === 'latencia' || i.kind === 'perdida', nota = resumenNota(i.note);
  const tecnico = i.kind === 'dns' ? `Servidores que no resolvían: ${i.detail}.` : resumenRuta(i);
  const boton = h('button', { onclick: () => abrirDetalle(i) }, nota ? 'Editar nota' : 'Detalle');
  boton.dataset.incidente = i.id;
  boton.setAttribute('aria-label', `${boton.textContent} del incidente del ${fecha(i.start)}`);
  const fila = h('tr', { className: nota ? 'con-nota' : tecnico ? 'con-detalle' : '' },
    h('td', {}, fecha(i.start)),
    h('td', {}, i.open ? 'En curso' : `${duracion((i.end - i.start) / 1000)}${i.truncated ? ' o más' : ''}`),
    h('td', {}, marca(COLOR(i)), TIPO[i.kind]), h('td', {}, ORIGEN[i.origin]),
    h('td', { className: 'num' }, lento ? ms(i.worstMs) : '—'), h('td', { className: 'num' }, lento ? `${numero(i.worstLoss, 1)} %` : '—'),
    h('td', { className: 'num no-informe' }, boton));
  if (!nota && !tecnico) return [fila];
  // En pantalla solo se ve la nota; el detalle técnico se añade al imprimir.
  return [fila, h('tr', { className: `seguimiento${nota ? '' : ' solo-informe'}` },
    h('td', { colSpan: 7 }, nota ? h('p', {}, nota) : null, tecnico ? h('p', { className: 'solo-informe' }, tecnico) : null))];
}

function marca(color) {
  const e = h('span', { className: 'marca' });
  e.style.background = color;
  return e;
}

function abrirDetalle(i) {
  const { route, normal } = i;
  $('detalle-titulo').textContent = `${TIPO[i.kind]} del ${fecha(i.start)}`;
  $('detalle-resumen').textContent = i.kind === 'dns' ? `Había conexión, pero no resolvían nombres los servidores DNS de este equipo: ${i.detail}.`
    : route ? `${resumenRuta(i)} Medida el ${fecha(route.hora)}. Un salto sin respuesta no siempre está caído: muchos equipos no contestan a propósito.`
    : i.open ? 'La ruta hasta internet se está midiendo.' : 'No se guardó la ruta hasta internet de este incidente.';
  const n = route ? Math.max(route.saltos.length, normal?.saltos.length || 0) : 0;
  const celda = (ruta, k) => h('td', {}, ruta.saltos[k]?.ip ? `${ruta.saltos[k].ip} (${ms(ruta.saltos[k].ms)})` : ruta.llega && k >= ruta.saltos.length ? '' : 'Sin respuesta');
  $('detalle-ruta').hidden = !n;
  $('detalle-ruta').replaceChildren(h('table', {},
    h('thead', {}, h('tr', {}, h('th', {}, 'Salto'), h('th', {}, 'En el incidente'), normal ? h('th', {}, 'Normalmente') : null)),
    h('tbody', {}, ...Array.from({ length: n }, (_, k) => h('tr', {}, h('td', {}, k + 1), celda(route, k), normal ? celda(normal, k) : null)))));
  for (const campo of ['ticket', 'contacto', 'texto']) $(`nota-${campo}`).value = i.note?.[campo] || '';
  mostrarError('error-detalle', '');
  $('form-detalle').onsubmit = guardar('detalle', 'error-detalle', () => pedir('nota', { id: i.id }, undefined, 'POST',
    { ticket: $('nota-ticket').value, contacto: $('nota-contacto').value, texto: $('nota-texto').value }));
  $('detalle').showModal();
}

// Si falla, el diálogo sigue abierto para no perder lo escrito.
const guardar = (dialogo, error, enviar) => async e => {
  e.preventDefault();
  try { await enviar(); $(dialogo).close(); refrescar(true); }
  catch (x) { mostrarError(error, x.message); }
};

async function cargarRegistro() {
  if (!red) return;
  registro = await json('registro', mes() ? { red, mes: mes() } : { red, horas: $('periodo').value });
  pintarRegistro();
}

let ultimaCarga = 0;
async function refrescar(forzar) {
  try {
    ahora = await json('monitor');
    pintarEstado();
    // Las listas solo se reconstruyen si cambian, para no cerrar el desplegable mientras se usa.
    const firma = JSON.stringify([ahora.names, ahora.network, ahora.contracts, ahora.months, ahora.open?.start, ahora.open?.origin]);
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

$('editar-contrato').onclick = () => {
  const elegida = red, c = ahora.contracts[red];
  $('contrato-red').textContent = `Se usan en el reporte mensual de ${ahora.names[red]}.`;
  $('contrato-proveedor').value = c?.proveedor || '';
  $('contrato-numero').value = c?.numero || '';
  $('contrato-disponibilidad').value = c?.disponibilidad ?? '';
  mostrarError('error-contrato', '');
  $('form-contrato').onsubmit = guardar('dialogo-contrato', 'error-contrato', () => pedir('contrato', { red: elegida }, undefined, 'POST', {
    proveedor: $('contrato-proveedor').value, numero: $('contrato-numero').value,
    disponibilidad: $('contrato-disponibilidad').value === '' ? null : Number($('contrato-disponibilidad').value)
  }));
  $('dialogo-contrato').showModal();
};
for (const b of document.querySelectorAll('[data-cerrar]')) b.onclick = () => b.closest('dialog').close();

$('exportar').onclick = () => {
  if (!registro) return;
  const numeroCsv = v => v === null ? '' : String(v).replace('.', ',');
  // El apóstrofo evita que Excel tome por fórmula una nota que empiece por estos signos.
  const textoCsv = v => /^[=+\-@]/.test(v || '') ? `'${v}` : v || '';
  const lineas = [['Inicio', 'Fin', 'Duración (s)', 'Tipo', 'Causa probable', 'Peor latencia (ms)', 'Pérdida máxima (%)', 'Observaciones', 'Ticket', 'Contacto', 'Nota', 'Detalle técnico'],
    ...registro.incidents.map(i => [fecha(i.start), i.open ? '' : fecha(i.end), Math.round((i.end - i.start) / 1000), TIPO[i.kind], ORIGEN[i.origin],
      ...(i.kind === 'caida' || i.kind === 'dns' ? ['', ''] : [numeroCsv(i.worstMs), numeroCsv(i.worstLoss)]),
      i.open ? 'En curso' : i.truncated ? 'La vigilancia se interrumpió antes del final' : '',
      ...['ticket', 'contacto', 'texto'].map(campo => textoCsv(i.note?.[campo])), i.kind === 'dns' ? `Servidores que no resolvían: ${i.detail}` : resumenRuta(i)])];
  // Punto y coma y marca BOM: así Excel en español lo abre bien con doble clic.
  const texto = '\ufeff' + lineas.map(f => f.map(c => `"${String(c).replaceAll('"', '""')}"`).join(';')).join('\r\n');
  const enlace = h('a', { href: URL.createObjectURL(new Blob([texto], { type: 'text/csv' })), download: `incidentes-${mes() || new Date().toISOString().slice(0, 10)}.csv` });
  enlace.click();
  setTimeout(() => URL.revokeObjectURL(enlace.href), 1000);
};

$('informe').onclick = () => print();
addEventListener('beforeprint', () => {
  if (!registro) return;
  $('informe-titulo').textContent = mes() ? `Reporte mensual de internet: ${nombreMes(mes())}` : 'Informe de disponibilidad de internet';
  $('informe-datos').textContent = `Red: ${ahora.names[red]}. Periodo: del ${fecha(registro.from)} al ${fecha(registro.to)}.`;
  todos = true;
  if ($('vigilancia').hidden) { location.hash = '#/vigilancia'; $('vigilancia').hidden = false; }
  pintarRegistro();
});
addEventListener('afterprint', () => { todos = false; if (registro) pintarIncidentes(); });

$('periodo').value = localStorage.getItem('periodo') || '24';
refrescar(true);
setInterval(() => { if (!document.hidden) refrescar(); }, 5000);
document.addEventListener('visibilitychange', () => { if (!document.hidden) refrescar(); });
