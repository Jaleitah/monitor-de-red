import { $, h, json, pedir, leer, datos, mostrarError, crearGrafica, preguntar } from './comun.js';
import './monitor.js';
import { diagnosticar, limiteVelocidad, resumen, ms, numero, velocidad } from './diagnostico.js';

// ---------- Secciones ----------

const enlaces = [...document.querySelectorAll('nav a')];
const vistas = [...document.querySelectorAll('.vista')];
function mostrarVista() {
  const pedida = location.hash.slice(2);
  const vista = vistas.some(v => v.dataset.vista === pedida) ? pedida : 'vigilancia';
  for (const v of vistas) v.hidden = v.dataset.vista !== vista;
  for (const a of enlaces)
    if (a.hash === `#/${vista}`) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  scrollTo(0, 0);
}
addEventListener('hashchange', mostrarVista);
mostrarVista();
// Un punto en el menú recuerda qué prueba sigue en marcha al cambiar de sección.
const enMarcha = (vista, si) => enlaces.find(a => a.hash === `#/${vista}`).classList.toggle('midiendo', si);

let estado = null;
let ocupado = false; // diagnóstico y velocidad no pueden coincidir: se falsearían

// ---------- Estado y adaptadores ----------

const nombreTipo = a => a.type === 'wifi' ? 'WiFi' : 'Ethernet';

function paso(nombre, { nivel, dato, texto }) {
  const li = document.querySelector(`[data-paso=${nombre}]`);
  if (nivel !== undefined) li.dataset.nivel = nivel;
  if (dato !== undefined) li.querySelector('.dato').textContent = dato;
  if (texto !== undefined) li.querySelector('.estado').textContent = texto;
}

async function actualizarEstado() {
  estado = await json('estado');
  mostrarError('aviso-agente', '');
  const activo = estado.adapters.find(a => a.active);
  paso('equipo', { dato: activo ? `${nombreTipo(activo)}${activo.mbps ? ` a ${velocidad(activo.mbps)}` : ''}` : 'Sin conexión' });
  paso('router', { dato: activo?.gateway || '—' });
  paso('internet', { dato: '1.1.1.1 y 8.8.8.8' });
  paso('dns', { dato: activo?.dns.join(', ') || '—' });

  const destinos = [['1.1.1.1', 'Cloudflare'], ['8.8.8.8', 'Google']];
  if (activo?.gateway) destinos.unshift([activo.gateway, 'Tu router']);
  $('destinos').replaceChildren(...destinos.map(([value, label]) => h('option', { value, label })));
  $('adaptadores').replaceChildren(...(estado.adapters.length ? estado.adapters.map(tarjeta) : [h('p', { className: 'nota' }, 'No se encontró ningún adaptador WiFi o Ethernet.')]));
}

function tarjeta(a) {
  const filas = [];
  const fila = (k, v) => { if (v) filas.push(h('dt', {}, k), h('dd', {}, v)); };
  fila('Estado', a.active ? 'Conectado, en uso' : a.up ? 'Conectado, sin usar' : 'Desconectado');
  if (a.wifi) {
    fila('Red', a.wifi.ssid);
    fila('Señal', `${a.wifi.signal} %${a.wifi.rssi ? ` (${a.wifi.rssi} dBm)` : ''}`);
    fila('Banda', [a.wifi.band, a.wifi.channel && `canal ${a.wifi.channel}`].filter(Boolean).join(', '));
    fila('Estándar', a.wifi.standard);
    const otros = a.wifi.accessPoints.filter(p => !p.connected);
    fila('Conectado a', a.wifi.bssid);
    if (otros.length) fila('Otros puntos', h('ul', { className: 'puntos' }, ...otros.map(p =>
      h('li', {}, [p.bssid, p.band, p.standard, `señal ${p.signal} %`].filter(Boolean).join(', ')))));
    fila('Enlace', `${velocidad(a.wifi.rxMbps)} de bajada, ${velocidad(a.wifi.txMbps)} de subida`);
  } else if (a.up && a.mbps) {
    fila('Enlace', velocidad(a.mbps) + (a.maxMbps ? ` de ${velocidad(a.maxMbps)} posibles` : ''));
    if (typeof a.fullDuplex === 'boolean') fila('Dúplex', a.fullDuplex ? 'Completo' : 'Semidúplex');
  }
  if (a.up) {
    fila('IP', a.ipv4.join(', '));
    fila('Router', a.gateway);
    fila('DNS', a.dns.join(', '));
    fila('Errores', a.errors ? `${numero(a.errors)} paquetes` : 'Ninguno');
  }
  fila('MAC', a.mac);
  return h('article', { className: 'adaptador panel' }, h('h2', {}, nombreTipo(a) + (a.physical ? '' : ' (virtual)')),
    h('span', { className: 'dato' }, a.description), h('dl', {}, ...filas));
}

// ---------- Diagnóstico ----------

function ocupar(si) {
  ocupado = si;
  $('diagnosticar').disabled = si;
  $('velocidad').disabled = si;
}

const textoSerie = r => r.mediana === null ? 'No responde al ping' : `${ms(r.mediana)}, ${r.perdidos ? `${numero(r.perdida)} % perdido` : 'sin pérdida'}`;

$('diagnosticar').onclick = async () => {
  ocupar(true);
  enMarcha('diagnostico', true);
  $('diagnosticar').textContent = 'Diagnosticando…';
  $('veredicto').replaceChildren(h('p', {}, 'Probando cada tramo de la conexión. Tarda unos segundos.'));
  for (const p of ['equipo', 'router', 'internet', 'dns']) paso(p, { nivel: 'midiendo', texto: '' });
  try {
    await actualizarEstado();
    if (estado.adapters.some(a => a.up && a.wifi)) {
      await json('escanear');
      await actualizarEstado();
    }
    const activo = estado.adapters.find(a => a.active) || estado.adapters.find(a => a.up);
    paso('equipo', { nivel: '' });
    const router = activo?.gateway ? await json('serie', { host: activo.gateway, n: 20 }) : null;
    paso('router', { nivel: '', texto: !router ? '' : router.arp ? 'Responde (ping bloqueado)' : textoSerie(resumen(router.samples)) });
    const internet = await Promise.all(['1.1.1.1', '8.8.8.8'].map(host => json('serie', { host, n: 20 })));
    const web = await json('web');
    const mejor = internet.map(i => resumen(i.samples)).sort((a, b) => a.perdidos - b.perdidos || a.mediana - b.mediana)[0];
    paso('internet', { nivel: '', texto: textoSerie(mejor) });
    const dns = await json('dns', { servidores: (activo?.dns || []).join(',') });
    const rapido = dns.servers.filter(x => x.ms !== null).map(x => x.ms).sort((a, b) => a - b)[0];
    paso('dns', { texto: !dns.resolves ? 'No resuelve nombres' : rapido === undefined ? 'Funciona' : `Responde en ${ms(rapido)}` });

    let down = null, falloVelocidad = null;
    if ($('con-velocidad').checked && web.ok && dns.resolves) {
      $('veredicto').replaceChildren(h('p', {}, 'Midiendo la velocidad. Tarda unos 25 segundos.'));
      try {
        const v = await medirVelocidad();
        if (v.fallback) falloVelocidad = `Solo respondió el servidor de reserva, que está más lejos: dio ${velocidad(v.down.mbps)}, pero tu línea puede dar más. Repite el test más tarde.`;
        else down = v.down.mbps;
      }
      catch (e) { falloVelocidad = `No se pudo medir la velocidad: ${e.message}`; }
    }

    const r = diagnosticar({ estado, router, internet, dns, web, down, contratada: contratada() });
    if (falloVelocidad) r.avisos.push(falloVelocidad);
    for (const p in r.pasos) paso(p, { nivel: r.pasos[p] });
    const etiqueta = { ok: r.avisos.length ? 'Sin averías, con mejoras posibles' : 'Todo en orden', warn: 'Hay algo que revisar', bad: 'Problema encontrado' }[r.nivel];
    $('veredicto').replaceChildren(
      h('p', { className: 'nota' }, etiqueta), h('h2', {}, r.titulo), h('p', {}, r.texto),
      ...(r.acciones.length ? [h('ul', {}, ...r.acciones.map(a => h('li', {}, a)))] : []),
      ...(r.avisos.length ? [h('h3', {}, 'Se puede mejorar'), h('ul', {}, ...r.avisos.map(a => h('li', {}, a)))] : []));
  } catch (e) {
    for (const p of ['equipo', 'router', 'internet', 'dns']) paso(p, { nivel: '' });
    $('veredicto').replaceChildren(h('p', { className: 'error' }, e.message));
  } finally {
    enMarcha('diagnostico', false);
    $('diagnosticar').textContent = 'Diagnosticar mi red';
    ocupar(false);
  }
};

// ---------- Velocidad ----------

const segundos = v => `${numero(v)} s`;
const grafVel = {};
for (const f of ['down', 'up']) {
  grafVel[f] = crearGrafica($(`graf-${f}`), { vacio: 'Sin medir', unidad: 'Mbps', minimo: 1, ejeX: segundos });
  grafVel[f]([], [0, 10]);
}
const cifra = (f, v) => $(`cifra-${f}`).replaceChildren(numero(v, v < 10 ? 2 : 1), ' ', h('small', {}, 'Mbps'));

const contratada = () => { const v = Number($('contratada').value); return v > 0 ? v : null; };

// Descarga y subida duran 10 s cada una: Mbps × 20 s / 8 bits.
function mostrarGasto() {
  const c = contratada(), mb = (c || 100) * 2.5;
  $('gasto').textContent = `Puede gastar hasta ${mb >= 1000 ? `${numero(mb / 1000, 1)} GB` : `${numero(mb)} MB`} en una línea de ${velocidad(c || 100)} y, mientras dura, frena a quien comparta la conexión.`;
}
$('contratada').value = localStorage.getItem('contratada') || '';
$('contratada').oninput = () => {
  if (contratada()) localStorage.setItem('contratada', contratada()); else localStorage.removeItem('contratada');
  mostrarGasto();
  pintarHistorial();
};
$('con-velocidad').checked = localStorage.getItem('con-velocidad') === 'si';
$('con-velocidad').onchange = e => localStorage.setItem('con-velocidad', e.target.checked ? 'si' : 'no');
mostrarGasto();

$('velocidad').onclick = async () => {
  ocupar(true);
  try { await actualizarEstado(); await medirVelocidad(); }
  catch (e) { mostrarError('error-velocidad', e.message); }
  finally { ocupar(false); }
};

// Mide, muestra y devuelve el resultado. Lanza un error si no se pudo terminar.
async function medirVelocidad() {
  mostrarError('error-velocidad', '');
  $('aviso-servidor').textContent = '';
  $('saturacion').textContent = $('limite').textContent = '';
  datos('datos-velocidad', []);
  const series = { down: [], up: [] };
  for (const f of ['down', 'up']) { $(`cifra-${f}`).textContent = '—'; grafVel[f]([], [0, 10]); }
  let fase = 'idle', final = null;
  enMarcha('velocidad', true);
  try {
    await leer('velocidad', {}, undefined, d => {
      if (d.notice) {
        $('aviso-servidor').textContent = d.notice;
        for (const f of ['down', 'up']) { series[f] = []; $(`cifra-${f}`).textContent = '—'; grafVel[f]([], [0, 10]); }
      } else if (d.phase) {
        fase = d.phase;
        $('velocidad').textContent = { idle: 'Midiendo ping…', down: 'Midiendo descarga…', up: 'Midiendo subida…' }[fase];
      } else if (d.done) {
        final = d.result;
        if (d.historyError) mostrarError('error-historial', `No se pudo guardar el test: ${d.historyError}`);
      }
      else if (d.t) {
        series[fase].push({ x: d.t, y: d.mbps, etiqueta: `${numero(d.mbps, 1)} Mbps a los ${numero(d.t, 1)} s` });
        grafVel[fase](series[fase], [0, Math.max(10, d.t)]);
        cifra(fase, d.mbps);
      }
    });
    if (!final) throw new Error('El test se cortó antes de terminar. Vuelve a intentarlo.');
    cifra('down', final.down.mbps);
    cifra('up', final.up.mbps);
    datos('datos-velocidad', [
      ['Ping en reposo', ms(final.idlePing)],
      ['Variación (jitter)', final.jitter === null ? '—' : `${numero(final.jitter, 1)} ms`],
      ['Ping al descargar', ms(final.down.loadedPing)],
      ['Ping al subir', ms(final.up.loadedPing)],
      ['Datos usados', `${numero(final.down.megabytes + final.up.megabytes)} MB`],
      ['Servidor', final.server]
    ]);
    const activo = estado?.adapters.find(a => a.active);
    const limite = activo && limiteVelocidad(activo, final.down.mbps, contratada());
    if (final.fallback) $('limite').textContent = 'Medido con el servidor de reserva, que está más lejos: tu línea puede dar más de lo que marca.';
    else if (limite) $('limite').textContent = limite.normal ? limite.aviso : `${limite.titulo}. ${limite.texto}`;
    else if (contratada()) $('limite').textContent = `Recibes el ${numero(100 * final.down.mbps / contratada())} % de tu velocidad contratada.`;
    else if (activo?.type === 'ethernet' && activo.mbps && Math.max(final.down.mbps, final.up.mbps) > activo.mbps * 0.9)
      $('limite').textContent = `El resultado está al límite de tu cable, que va a ${velocidad(activo.mbps)}. Tu línea de internet podría ser más rápida.`;
    const cargas =[final.down.loadedPing, final.up.loadedPing].filter(v => v !== null);
    if (final.idlePing !== null && cargas.length) {
      const sube = Math.max(0, Math.max(...cargas) - final.idlePing);
      $('saturacion').textContent = sube < 30
        ? `Con la línea ocupada el ping sube solo ${ms(sube)}: las videollamadas aguantan bien.`
        : sube < 100 ? `Con la línea ocupada el ping sube ${ms(sube)}: puedes notar tirones en las videollamadas cuando alguien descargue archivos.`
          : `Con la línea ocupada el ping sube ${ms(sube)}: habrá cortes en las videollamadas cuando alguien descargue o suba archivos. Si tu router tiene QoS o SQM, actívalo.`;
    }
    cargarHistorial();
    return final;
  } finally { enMarcha('velocidad', false); $('velocidad').textContent = 'Medir velocidad'; }
}

// ---------- Historial ----------

let tests = [];
const nombreRed = n => !n ? 'Desconocida' : n.type === 'wifi' ? ['WiFi', n.ssid, n.band].filter(Boolean).join(' ') : `Ethernet${n.mbps ? ` a ${velocidad(n.mbps)}` : ''}`;
const mediana = v => { const o = v.filter(x => x !== null).sort((a, b) => a - b); return o.length ? o[Math.floor(o.length / 2)] : null; };
const filas = (id, datos) => $(id).querySelector('tbody').replaceChildren(...datos.map(f => h('tr', {}, ...f.map(c => h('td', {}, c)))));

function pintarHistorial() {
  const hay = tests.length > 0, c = contratada();
  $('historial').hidden = $('borrar-historial').hidden = !hay;
  $('historial-vacio').hidden = hay;
  const bajada = v => velocidad(v) + (c ? ` (${numero(100 * v / c)} %)` : '');
  const redes = new Map();
  for (const t of tests) {
    // El segundo router o repetidor cuenta como otra red, aunque comparta nombre.
    // Los medidos con el servidor de reserva van aparte: no son comparables.
    const clave = nombreRed(t.network) + (t.network?.bssid ? `, ${t.network.bssid}` : '') + (t.fallback ? ' (servidor de reserva)' : '');
    redes.set(clave, [...(redes.get(clave) || []), t]);
  }
  filas('por-red', [...redes].map(([red, ts]) => [red, String(ts.length), bajada(mediana(ts.map(t => t.down.mbps))), velocidad(mediana(ts.map(t => t.up.mbps))), ms(mediana(ts.map(t => t.idlePing)))]));
  filas('tests', tests.slice(0, 20).map(t => {
    const carga = [t.down.loadedPing, t.up.loadedPing].filter(v => v !== null);
    return [new Date(t.date).toLocaleString('es', { dateStyle: 'short', timeStyle: 'short' }), nombreRed(t.network), t.network?.signal ? `${t.network.signal} %` : '—',
      bajada(t.down.mbps), velocidad(t.up.mbps), ms(t.idlePing), carga.length ? ms(Math.max(...carga)) : '—', t.server];
  }));
}

async function cargarHistorial() {
  try { tests = await json('historial'); pintarHistorial(); }
  catch (e) { mostrarError('error-historial', e.message); }
}

$('borrar-historial').onclick = async () => {
  if (!await preguntar({ titulo: '¿Borrar el historial de velocidad?', texto: 'Se borrarán todos los tests guardados. No se puede deshacer.', aceptar: 'Borrar historial', peligro: true })) return;
  try { await pedir('borrar-historial', {}, undefined, 'POST'); mostrarError('error-historial', ''); await cargarHistorial(); }
  catch (e) { mostrarError('error-historial', e.message); }
};

// ---------- Ping en vivo ----------

const VENTANA = 120; // segundos
const pintarPing = crearGrafica($('graf-ping'), {
  vacio: 'Pulsa Iniciar para enviar un ping cada segundo. Las líneas rojas serán paquetes perdidos.',
  unidad: 'milisegundos', minimo: 10, ejeX: v => v < 0 ? 'hace 2 min' : 'ahora'
});
pintarPing([], [0, 1]);
let control = null;

$('form-ping').onsubmit = async e => {
  e.preventDefault();
  if (control) { control.abort(); return; }
  control = new AbortController();
  const destino = $('destino').value.trim();
  const muestras = [];
  mostrarError('error-ping', '');
  datos('datos-ping', []);
  pintarPing([], [0, 1]);
  $('tabla-ping').hidden = true;
  enMarcha('ping', true);
  $('ping').textContent = 'Detener';
  $('destino').disabled = true;
  try {
    await leer('ping', { host: destino }, control.signal, d => {
      if (d.ip) return;
      muestras.push({ y: d.ms, hora: new Date() });
      const ahora = Date.now();
      const ultimas = muestras.filter(m => ahora - m.hora <= VENTANA * 1000);
      const hora = m => m.hora.toLocaleTimeString('es');
      const valor = m => m.y === null ? 'Sin respuesta' : ms(m.y);
      pintarPing(ultimas.map(m => ({ x: (m.hora - ahora) / 1000, y: m.y, etiqueta: `${valor(m)} a las ${hora(m)}` })), [-VENTANA, 0]);
      const r = resumen(muestras.map(m => m.y));
      datos('datos-ping', [
        ['Último', valor(muestras.at(-1))], ['Mediana', ms(r.mediana)], ['Máximo', ms(r.max)],
        ['Variación (jitter)', r.jitter === null ? '—' : `${numero(r.jitter, 1)} ms`],
        ['Perdidos', `${r.perdidos} de ${r.enviados} (${numero(r.perdida, 1)} %)`]
      ]);
      $('tabla-ping').hidden = false;
      $('tabla-ping').querySelector('tbody').replaceChildren(...ultimas.slice(-20).reverse().map(m => h('tr', {}, h('td', {}, hora(m)), h('td', {}, valor(m)))));
    });
  } catch (err) { if (err.name !== 'AbortError') mostrarError('error-ping', err.message); }
  finally {
    control = null;
    enMarcha('ping', false);
    $('ping').textContent = 'Iniciar';
    $('destino').disabled = false;
  }
};

// ---------- Inicio ----------

async function refrescar() {
  try { await actualizarEstado(); } catch (e) { mostrarError('aviso-agente', e.message); }
}
const siVisible = () => { if (!document.hidden && !ocupado) refrescar(); };
refrescar();
cargarHistorial();
setInterval(siVisible, 10000);
document.addEventListener('visibilitychange', siVisible);
