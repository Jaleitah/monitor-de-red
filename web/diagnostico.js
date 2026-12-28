// Interpreta las mediciones. No toca la página ni la red: recibe datos y devuelve conclusiones.

export function resumen(samples) {
  const ok = samples.filter(s => s !== null);
  const orden = [...ok].sort((a, b) => a - b);
  let saltos = 0;
  for (let i = 1; i < ok.length; i++) saltos += Math.abs(ok[i] - ok[i - 1]);
  return {
    enviados: samples.length,
    perdidos: samples.length - ok.length,
    perdida: samples.length ? 100 * (samples.length - ok.length) / samples.length : 0,
    mediana: orden.length ? orden[Math.floor(orden.length / 2)] : null,
    max: orden.length ? orden[orden.length - 1] : null,
    jitter: ok.length > 1 ? saltos / (ok.length - 1) : null
  };
}

export const ms = v => v === null || v === undefined ? '—' : v < 1 ? '<1 ms' : `${Math.round(v)} ms`;
export const numero = (v, d = 0) => v.toLocaleString('es', { maximumFractionDigits: d });
export const velocidad = m => m >= 1000 ? `${numero(m / 1000, 1)} Gbps` : `${numero(m, m < 10 ? 1 : 0)} Mbps`;

// Un solo paquete perdido puede ser casualidad; dos o más ya es una señal.
const pierde = r => r.perdidos >= 2;

/** Otro punto de acceso de la misma red claramente mejor que el actual, o null. */
export function mejorPunto(wifi) {
  const actual = wifi?.accessPoints?.find(p => p.connected);
  if (!actual) return null;
  const banda = p => p.band === '2,4 GHz' ? 0 : 1;
  return wifi.accessPoints
    .filter(p => !p.connected && p.signal >= 60 && banda(p) >= banda(actual) && p.generation >= actual.generation)
    // Con la misma tecnología hace falta bastante más señal para que compense cambiar.
    .filter(p => p.signal >= actual.signal + 15 || (p.signal >= actual.signal && (banda(p) > banda(actual) || p.generation > actual.generation)))
    .sort((a, b) => b.generation - a.generation || b.signal - a.signal)[0] || null;
}

const describir = p => [p.standard, p.band, `señal del ${p.signal} %`].filter(Boolean).join(', ');

/**
 * Compara el test con lo contratado y busca qué lo limita.
 * Devuelve null si no hay datos o la velocidad es la esperada.
 */
export function limiteVelocidad(a, down, contratada) {
  if (!contratada || !down || down >= contratada * 0.7) return null;
  const parte = `Recibes ${velocidad(down)} de los ${velocidad(contratada)} contratados (${numero(100 * down / contratada)} %)`;

  if (a.type === 'ethernet') {
    if (a.mbps && a.mbps < contratada && down > a.mbps * 0.8) return {
      normal: false, culpable: 'equipo', titulo: parte, texto: `El cable solo enlaza a ${velocidad(a.mbps)}, y ese es el tope que estás alcanzando.`,
      acciones: ['Cambia el cable por uno de categoría 5e o superior.', 'Usa un puerto gigabit del router.']
    };
    return {
      normal: false, culpable: 'internet', titulo: parte, texto: 'El cable no es el límite, así que la causa está en el router, en la línea o en otro equipo que esté usando internet.',
      acciones: ['Repite el test sin nadie más descargando.', 'Reinicia el router.', 'Si sigue igual, reclama a tu proveedor con el historial de mediciones.']
    };
  }

  const w = a.wifi;
  if (!w) return { normal: false, culpable: 'equipo', titulo: parte, texto: 'No se pudo leer el estado del WiFi para saber qué lo limita.', acciones: ['Repite el test con cable para comparar.'] };
  const debil = w.signal < 60, lenta = w.band === '2,4 GHz';
  if (debil || lenta) return {
    normal: false, culpable: 'equipo', titulo: parte,
    texto: `Lo limita el WiFi: ${[debil && `la señal es del ${w.signal} %`, lenta && 'usas la banda de 2,4 GHz'].filter(Boolean).join(' y ')}.`,
    acciones: [debil ? 'Acércate al router y repite el test.' : null, lenta ? 'Conéctate a la red de 5 GHz.' : null, 'Para la velocidad completa, usa un cable gigabit.'].filter(Boolean)
  };
  // Del enlace WiFi se aprovecha en la práctica cerca del 60 %.
  if (contratada > w.rxMbps * 0.6 && down >= w.rxMbps * 0.4) return {
    normal: true, aviso: `${parte}. Es lo normal para tu enlace WiFi de ${velocidad(w.rxMbps)}; para acercarte al total necesitas un cable gigabit.`
  };
  return {
    normal: false, culpable: 'internet', titulo: parte, texto: `Tu WiFi enlaza a ${velocidad(w.rxMbps)} con buena señal, así que debería dar más.`,
    acciones: ['Repite el test con cable: si mejora, el problema es el WiFi; si no, la línea.', 'Comprueba que nadie más está descargando.', 'Actualiza el controlador WiFi.']
  };
}

/**
 * datos: { estado, router, internet: [], dns, web, down, contratada }. Lo que no se pudo medir llega como null.
 * down es la descarga medida en Mbps.
 */
export function diagnosticar({ estado, router, internet, dns, web, down = null, contratada = null }) {
  const pasos = { equipo: 'ok', router: 'none', internet: 'none', dns: 'none' };
  const activo = estado.adapters.find(a => a.active) || estado.adapters.find(a => a.up);
  const fin = (nivel, titulo, texto, acciones = []) => ({ nivel, titulo, texto, acciones, pasos, avisos: activo ? avisosDe(activo) : [] });

  if (!activo) {
    pasos.equipo = 'bad';
    return fin('bad', 'Este equipo no está conectado a ninguna red', 'No hay ningún adaptador WiFi o Ethernet con conexión.',
      ['Conecta el cable o activa el WiFi y elige tu red.', 'Si usas cable, comprueba que se enciende la luz del puerto.']);
  }
  const sinIp = !activo.ipv4.length || activo.ipv4.every(ip => ip.startsWith('169.254.'));
  if (sinIp || !activo.gateway) {
    if (sinIp || activo.physical) {
      pasos.equipo = 'bad';
      return fin('bad', 'El router no le ha dado una dirección válida a este equipo',
        'Hay conexión física, pero falta la configuración que entrega el router.',
        ['Desconecta y vuelve a conectar la red.', 'Reinicia el router.', 'Comprueba que la IP está configurada como automática.']);
    }
  }
  const punto = mejorPunto(activo.wifi);
  if (avisosDe(activo).length) pasos.equipo = 'warn';

  const wifi = activo.type === 'wifi';
  const r = router ? resumen(router.samples) : null;
  const redes = internet.map(s => resumen(s.samples));
  const conPing = redes.filter(s => s.mediana !== null);
  const hayInternet = conPing.length > 0 || web.ok || web.portal;
  const routerMudo = !r || r.mediana === null;
  const porArp = routerMudo && router?.arp; // tiene el ping bloqueado, pero está encendido y al alcance

  // Muchos routers ignoran el ping: si internet funciona, no es un fallo.
  pasos.router = !routerMudo ? (pierde(r) || r.mediana > 20 ? 'warn' : 'ok') : porArp ? 'ok' : hayInternet ? 'none' : 'bad';

  if (!hayInternet) {
    pasos.internet = 'bad';
    if (routerMudo && !porArp) return fin('bad', 'No hay comunicación con el router', 'El equipo está conectado, pero el router no responde y no hay internet.',
      ['Reinicia el router y espera dos minutos.', wifi ? 'Acércate al router o prueba con cable.' : 'Prueba con otro cable y otro puerto del router.']);
    return fin('bad', 'El router responde, pero no hay internet', 'Tu red local funciona. El corte está entre el router y tu proveedor.',
      ['Mira si el router tiene alguna luz roja o apagada.', 'Reinicia el router.', 'Si sigue igual, llama a tu proveedor: el fallo no está en este equipo.']);
  }

  if (web.portal) {
    pasos.internet = 'warn';
    return fin('warn', 'Esta red pide iniciar sesión', 'Algo intercepta la navegación, como hacen las redes de hoteles o cafeterías.',
      ['Abre el navegador y completa la página de acceso de la red.']);
  }

  const mejor = [...conPing].sort((a, b) => a.perdidos - b.perdidos || a.mediana - b.mediana)[0];
  // Si un destino va bien, la línea va bien: el problema sería de los otros destinos.
  const pierdeInternet = mejor && pierde(mejor);
  const lento = mejor && mejor.mediana > 100;
  pasos.internet = pierdeInternet || lento ? 'warn' : 'ok';

  const propios = dns.servers.filter(s => s.ms !== null);
  const dnsPropio = propios.length ? Math.min(...propios.map(s => s.ms)) : null;
  const referencias = dns.reference.filter(s => s.ms !== null);
  const dnsRef = referencias.length ? referencias.reduce((a, b) => a.ms <= b.ms ? a : b) : null;
  const dnsLento = dnsPropio !== null && dnsRef && dnsPropio > 80 && dnsPropio > dnsRef.ms * 2;
  const dnsCaido = dns.servers.length > propios.length;
  pasos.dns = !dns.resolves ? 'bad' : dnsLento || dnsCaido ? 'warn' : 'ok';

  if (!dns.resolves) return fin('bad', 'Hay internet, pero falla el DNS',
    'El DNS convierte los nombres de las webs en direcciones. Sin él las páginas no abren aunque la conexión funcione.',
    ['Cambia el DNS de Windows a 1.1.1.1 o 8.8.8.8.', 'Reinicia el router.']);

  if (punto) {
    const actual = activo.wifi.accessPoints.find(p => p.connected);
    const v = fin('warn', 'Estás conectado al punto WiFi equivocado',
      `Usas uno con ${describir(actual)}. Hay otro de la misma red con ${describir(punto)}.` +
      (contratada && down && down < contratada * 0.7 ? ` Ahora recibes ${velocidad(down)} de ${velocidad(contratada)}.` : ''),
      ['Apaga y enciende el WiFi del equipo para que vuelva a elegir.',
        'Si vuelve al mismo, ponle otro nombre a la red del repetidor o segundo router, o desconéctalo si no lo necesitas.',
        `El bueno es ${punto.bssid}; el actual, ${actual.bssid}.`]);
    v.avisos = avisosDe(activo, false);
    return v;
  }

  if (r && !routerMudo && pierde(r)) return fin('warn', `Se pierden datos antes de llegar al router (${numero(r.perdida)} %)`,
    'El problema está en la red local, no en tu proveedor.',
    wifi ? ['Acércate al router o quita obstáculos.', 'Prueba la banda de 5 GHz o el cable para comparar.']
      : ['Cambia el cable de red.', 'Prueba otro puerto del router.']);

  if (r && !routerMudo && r.mediana > 20) return fin('warn', `El router tarda ${ms(r.mediana)} en responder`,
    'En una red local lo normal son menos de 10 ms. La red local o el router están sobrecargados.',
    [wifi ? 'Acércate al router o prueba con cable.' : 'Comprueba si otro equipo está descargando.', 'Reinicia el router.']);

  if (pierdeInternet) return fin('warn', `Se pierden datos hacia internet (${numero(mejor.perdida)} %)`,
    routerMudo ? 'Tu router no responde al ping, así que no se puede saber si la pérdida empieza en la red local o en el proveedor.'
      : 'Tu router responde bien, así que lo más probable es que el fallo esté en tu proveedor.',
    ['Repite la prueba en unos minutos.', 'Si continúa, pasa estos datos a tu proveedor.']);

  if (lento) return fin('warn', `Internet responde lento (${ms(mejor.mediana)})`,
    'No se pierden datos, pero la demora se nota en las videollamadas.',
    ['Comprueba si alguien está descargando o si tienes una VPN activa.', 'Haz el test de velocidad para ver si la línea se satura.']);

  if (!web.ok) {
    pasos.internet = 'warn';
    return fin('warn', 'Internet responde, pero la navegación web no',
      'El ping y el DNS funcionan, así que algo puede estar bloqueando las webs.',
      ['Revisa el cortafuegos, el antivirus, el proxy o la VPN.']);
  }

  const limite = limiteVelocidad(activo, down, contratada);
  if (limite && !limite.normal) {
    pasos[limite.culpable] = 'warn';
    return fin('warn', limite.titulo, limite.texto, limite.acciones);
  }

  if (dnsCaido) return fin('warn', propios.length ? 'Uno de tus servidores DNS no responde' : 'Tus servidores DNS no contestan a la prueba directa',
    'Puedes navegar, pero algunas páginas pueden tardar en empezar a cargar.',
    ['Revisa los DNS configurados en Windows o en el router.']);

  if (dnsLento) return fin('warn', 'Tu DNS es lento',
    `Tarda ${ms(dnsPropio)}; ${dnsRef.server} responde en ${ms(dnsRef.ms)}. Las páginas tardan más en empezar a cargar.`,
    [`Cambia el DNS de Windows a ${dnsRef.server}.`]);

  const final = fin('ok', 'Tu conexión funciona bien',
    (mejor ? `Internet responde en ${ms(mejor.mediana)} y no se detecta pérdida de datos.` : 'Puedes navegar, aunque esta red bloquea el ping y no se puede medir la demora.') +
    (down ? ` La descarga es de ${velocidad(down)}${contratada ? '' : '; indica tu velocidad contratada para saber si es la que pagas'}.` : ''));
  if (limite) final.avisos.push(limite.aviso);
  return final;
}

/** Cosas mejorables del adaptador aunque la conexión funcione. */
export function avisosDe(a, conPunto = true) {
  const avisos = [];
  if (a.type === 'ethernet' && a.physical && a.mbps) {
    if (a.maxMbps && a.mbps < a.maxMbps) avisos.push(
      `El cable va a ${velocidad(a.mbps)}, pero tu tarjeta admite ${velocidad(a.maxMbps)}. ` +
      (a.fixedSpeed ? 'La velocidad está fijada a mano en Windows: ponla en negociación automática.'
        : 'Suele ser un cable dañado o de categoría 5, o un puerto de router o switch limitado. Prueba primero con otro cable.'));
    if (a.fullDuplex === false) avisos.push('El cable trabaja en semidúplex, que reduce mucho el rendimiento. Cambia el cable o el puerto.');
  }
  if (a.packets > 10000 && a.errors / a.packets > 0.001) avisos.push(`El adaptador acumula ${numero(a.errors)} paquetes con error.`);
  if (a.wifi) {
    const punto = conPunto && mejorPunto(a.wifi);
    if (punto) avisos.push(`Hay otro punto WiFi de tu red mejor que el que usas: ${describir(punto)} (${punto.bssid}).`);
    if (a.wifi.signal < 50) avisos.push(`La señal WiFi es débil (${a.wifi.signal} %). Acércate al router.`);
    if (a.wifi.band === '2,4 GHz') avisos.push('Usas la banda de 2,4 GHz, más lenta y con más interferencias. Si tu router tiene 5 GHz, úsala.');
    if (!a.wifi.secured) avisos.push('Esta red WiFi no tiene contraseña: otros pueden ver el tráfico sin cifrar.');
  }
  return avisos;
}
