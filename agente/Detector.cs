using System;
using System.Collections.Generic;
using System.Linq;

// Una ronda de comprobación: router y varios destinos de internet a la vez.
class Muestra
{
    public DateTime Time;
    public bool Link;            // el equipo tiene una red con salida
    public double? Gateway;      // ping al router
    public double? Arp;          // respuesta del router por ARP, solo se prueba si hace falta para saber la causa
    public bool? Dns;            // algún servidor DNS del equipo resuelve; null si no se probó en esta ronda
    public double?[] Targets;    // ping a cada destino
    public double? Tcp;          // conexión web, solo se prueba si ningún destino responde al ping

    public bool Reachable { get { return Tcp != null || Targets.Any(t => t != null); } }
}

class Incidente
{
    public string Kind;          // caida, latencia, perdida, dns
    public string Origin;        // proveedor, local, equipo, desconocido, dns
    public DateTime Start, End;
    public double? WorstMs;
    public double WorstLoss;
    public bool Truncated;       // la vigilancia se interrumpió antes de ver el final
    public string Network;
    public string Detail;        // servidores DNS que fallaron
    public object Route, Normal; // ruta hacia internet durante el incidente y en condiciones normales

    internal readonly Dictionary<string, int> Votes = new Dictionary<string, int>();
    internal void Vote(string origin)
    {
        int n;
        Votes.TryGetValue(origin, out n);
        Votes[origin] = n + 1;
        Origin = Votes.OrderByDescending(v => v.Value).First().Key;
    }
}

// Convierte muestras en incidentes. No usa la red ni el reloj, para poder probarlo con datos simulados.
class Detector
{
    // Con una muestra cada 5 segundos: 1 minuto para la latencia y 5 para la pérdida.
    const int LatencyWindow = 12, LossWindow = 60, LossMinimum = 24, LostPackets = 3;

    readonly double highMs, highLoss;
    readonly List<Muestra> window = new List<Muestra>();
    readonly List<Muestra> failing = new List<Muestra>();
    int okStreak;
    DateTime firstOk;
    bool gatewayAnswers, arpAnswers, pingWorks, dnsWorks;
    int dnsOk, dnsBad;
    DateTime firstDnsOk, firstDnsBad;

    public Incidente Open { get; private set; }
    public bool GatewayAnswers { get { return gatewayAnswers; } }
    public bool ArpAnswers { get { return arpAnswers; } }
    public bool DnsTrouble { get { return dnsBad > 0; } }
    public Action<Incidente> Opened = i => { }, Closed = i => { };

    public Detector(double highMs, double highLoss)
    {
        this.highMs = highMs;
        this.highLoss = highLoss;
    }

    public void Add(Muestra m)
    {
        if (m.Gateway != null) gatewayAnswers = true;
        if (m.Arp != null) arpAnswers = true;
        if (m.Targets.Any(t => t != null)) pingWorks = true;
        bool fail = !m.Link || !m.Reachable;

        if (fail) { failing.Add(m); okStreak = 0; }
        else
        {
            if (okStreak++ == 0) firstOk = m.Time;
            if (Open == null || Open.Kind != "caida") failing.Clear();
        }

        if (Open != null && Open.Kind == "caida")
        {
            if (fail) Open.Vote(OutageOrigin(m));
            // Dos respuestas seguidas para no dar por terminado un corte que parpadea.
            else if (okStreak >= 2) { Close(firstOk, false); failing.Clear(); window.Clear(); }
            return;
        }
        if (failing.Count >= 2)
        {
            if (Open != null) Close(failing[0].Time, false);
            Open = new Incidente { Kind = "caida", Start = failing[0].Time, WorstLoss = 100 };
            foreach (var f in failing) Open.Vote(OutageOrigin(f));
            dnsOk = dnsBad = 0;
            Opened(Open);
            return;
        }

        window.Add(m);
        if (window.Count > LossWindow) window.RemoveAt(0);
        if (!fail && m.Dns != null) Names(m);
        if (Open == null || Open.Kind != "dns") Degradation(m);
    }

    // Hay conexión pero los nombres no se resuelven: para quien navega es como no tener internet.
    void Names(Muestra m)
    {
        if (m.Dns.Value)
        {
            dnsWorks = true;
            if (dnsOk++ == 0) firstDnsOk = m.Time;
            if (Open == null || Open.Kind != "dns") dnsBad = 0;
            else if (dnsOk >= 2) { dnsBad = 0; Close(firstDnsOk, false); }
            return;
        }
        dnsOk = 0;
        if (dnsBad++ == 0) firstDnsBad = m.Time;
        // Si nunca ha contestado en esta red, su silencio no indica una avería.
        if (!dnsWorks || dnsBad < 2 || (Open != null && Open.Kind == "dns")) return;
        if (Open != null) Close(firstDnsBad, false);
        Open = new Incidente { Kind = "dns", Origin = "dns", Start = firstDnsBad };
        Opened(Open);
    }

    // Cierra lo que esté abierto cuando se interrumpe la vigilancia (suspensión, cambio de red, salida).
    public void Interrupt(DateTime last, bool newNetwork)
    {
        if (Open != null) Close(last, true);
        window.Clear();
        failing.Clear();
        okStreak = dnsOk = dnsBad = 0;
        if (newNetwork) gatewayAnswers = arpAnswers = pingWorks = dnsWorks = false;
    }

    string OutageOrigin(Muestra m)
    {
        if (!m.Link) return "equipo";
        if (m.Gateway != null) return "proveedor";
        if (gatewayAnswers) return "local";
        // Router con el ping bloqueado: decide ARP. Si tampoco contestó nunca por ahí, su silencio no dice nada.
        if (m.Arp != null) return "proveedor";
        return arpAnswers ? "local" : "desconocido";
    }

    void Degradation(Muestra m)
    {
        var recent = window.Skip(Math.Max(0, window.Count - LatencyWindow)).ToList();
        double? latency = recent.Count >= LatencyWindow ? BestMedian(recent) : null;
        int lost = BestLost(window);
        double loss = window.Count >= LossMinimum ? 100.0 * lost / window.Count : 0;

        if (Open == null)
        {
            if (window.Count >= LossMinimum && lost >= LostPackets && loss >= highLoss)
                Begin("perdida", window.First(LostByBest(window)).Time);
            else if (latency > highMs)
                Begin("latencia", recent.First(s => Fastest(s) > highMs).Time);
        }
        if (Open == null) return;

        if (latency != null) Open.WorstMs = Math.Max(Open.WorstMs ?? 0, latency.Value);
        Open.WorstLoss = Math.Max(Open.WorstLoss, loss);
        Open.Vote(SlowOrigin(recent, latency));

        // El margen evita abrir y cerrar sin parar cuando el valor ronda el límite.
        if (Open.Kind == "latencia" && latency != null && latency < highMs * 0.9)
        {
            // El final real es la primera respuesta rápida tras la última lenta, no el momento de confirmarlo.
            int slow = recent.FindLastIndex(s => Fastest(s) > highMs);
            Close(slow + 1 < recent.Count ? recent[slow + 1].Time : m.Time, false);
        }
        else if (Open.Kind == "perdida" && BestLost(window.Skip(Math.Max(0, window.Count - LossMinimum)).ToList()) == 0)
        {
            var last = window.LastOrDefault(LostByBest(window));
            Close(last == null || last.Time < Open.Start ? m.Time : last.Time, false);
            window.Clear();
        }
    }

    void Begin(string kind, DateTime start)
    {
        Open = new Incidente { Kind = kind, Start = start };
        Open.Vote(SlowOrigin(window, null));
        Opened(Open);
    }

    void Close(DateTime end, bool truncated)
    {
        var closed = Open;
        closed.End = end < closed.Start ? closed.Start : end;
        closed.Truncated = truncated;
        Open = null;
        Closed(closed);
    }

    string SlowOrigin(List<Muestra> samples, double? latency)
    {
        if (!gatewayAnswers)
        {
            // Si ARP va y vuelve rápido, la demora no está en la red local. Lo contrario no prueba nada:
            // ARP varía mucho en WiFi, y sus reintentos ocultan la pérdida.
            double? arp = Median(samples.Select(s => s.Arp));
            return Open.Kind == "latencia" && arp != null && arp <= Math.Max(20, (latency ?? highMs) * 0.5) ? "proveedor" : "desconocido";
        }
        int lost = window.Count(s => s.Gateway == null);
        double? gateway = Median(samples.Select(s => s.Gateway));
        bool lossy = lost >= LostPackets && 100.0 * lost / window.Count >= highLoss;
        bool slow = gateway != null && gateway > Math.Max(20, (latency ?? highMs) * 0.5);
        return lossy || slow ? "local" : "proveedor";
    }

    // Se juzga por el mejor destino: si uno va bien, la línea va bien y el problema es del otro servidor.
    IEnumerable<IEnumerable<double?>> Series(List<Muestra> samples)
    {
        if (!pingWorks) return new[] { samples.Select(s => s.Tcp) };
        return Enumerable.Range(0, samples.Count == 0 ? 0 : samples[0].Targets.Length).Select(i => samples.Select(s => s.Targets[i]));
    }

    public double? BestMedian(List<Muestra> samples) { return Series(samples).Select(s => Median(s)).Min(); }

    public int BestLost(List<Muestra> samples)
    {
        return samples.Count == 0 ? 0 : Series(samples).Min(s => s.Count(v => v == null));
    }

    // Muestras perdidas por el destino que menos pierde.
    Func<Muestra, bool> LostByBest(List<Muestra> samples)
    {
        if (!pingWorks) return s => s.Tcp == null;
        int best = Enumerable.Range(0, samples[0].Targets.Length).OrderBy(i => samples.Count(s => s.Targets[i] == null)).First();
        return s => s.Targets[best] == null;
    }

    public static double? Fastest(Muestra s) { return s.Targets.Concat(new[] { s.Tcp }).Min(); }

    public static double? Median(IEnumerable<double?> values)
    {
        var sorted = values.Where(v => v != null).Select(v => v.Value).OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? (double?)null : sorted[sorted.Length / 2];
    }
}
