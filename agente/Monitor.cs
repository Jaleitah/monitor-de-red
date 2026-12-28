using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// Vigila la conexión sin parar y guarda en la carpeta "datos":
//   minutos-AAAA-MM.csv  un resumen por minuto
//   incidentes.jsonl     una línea por caída, latencia alta o pérdida
//   abierto.json         el incidente en curso, por si el equipo se apaga
//   redes.json           nombre de cada red
//   notas.json           lo que el usuario anota en cada incidente
//   contratos.json       proveedor y disponibilidad prometida de cada red
class Monitor
{
    readonly string folder;
    readonly IPAddress[] targets;
    readonly int interval;
    readonly double highMs, highLoss;
    readonly Detector detector;
    readonly object gate = new object();
    readonly ManualResetEvent stop = new ManualResetEvent(false);
    readonly DateTime started = DateTime.UtcNow;
    Thread thread;

    // Red actual: se identifica por la dirección física del router, que no cambia entre WiFi y cable.
    string network, signature;
    Dictionary<string, string> names = new Dictionary<string, string>();
    Dictionary<string, Nota> notes = new Dictionary<string, Nota>();
    Dictionary<string, Contrato> contracts = new Dictionary<string, Contrato>();
    // Ruta con la red sana, para poder compararla con la de un incidente.
    object normalRoute;
    DateTime normalTime;
    string dnsServers;
    int round;
    readonly List<Muestra> minute = new List<Muestra>();
    DateTime minuteStart;
    Muestra last;
    bool paused;
    string storageError;

    public Action<Incidente, bool> Notify = (incident, closed) => { };

    public Monitor(string folder, IEnumerable<string> targets, int interval, double highMs, double highLoss)
    {
        this.folder = folder;
        this.targets = targets.Select(t => IPAddress.Parse(t)).ToArray();
        this.interval = Math.Max(2, interval);
        this.highMs = highMs;
        this.highLoss = highLoss;
        detector = new Detector(highMs, highLoss);
        detector.Opened = i =>
        {
            i.Network = network;
            if (i.Kind == "dns") i.Detail = dnsServers;
            else if (i.Origin != "equipo") { i.Normal = normalRoute; CaptureRoute(i); }
            SaveOpen();
            Notify(i, false);
        };
        detector.Closed = i => { Append("incidentes.jsonl", Serialize(i) + Environment.NewLine); SaveOpen(); Notify(i, true); };
    }

    public void Start()
    {
        Directory.CreateDirectory(folder);
        names = Load("redes.json", names);
        notes = Load("notas.json", notes);
        contracts = Load("contratos.json", contracts);
        RecoverOpen();
        thread = new Thread(Loop) { IsBackground = true };
        thread.Start();
    }

    public void Stop()
    {
        stop.Set();
        if (!thread.Join(6000)) return;
        lock (gate)
        {
            if (last != null) detector.Interrupt(last.Time, false);
            FlushMinute();
        }
    }

    // ---------- Vigilancia ----------

    void Loop()
    {
        DateTime previous = DateTime.MinValue, settle = DateTime.UtcNow.AddSeconds(30);
        while (!stop.WaitOne(0))
        {
            var watch = Stopwatch.StartNew();
            try
            {
                // Un hueco largo significa que el equipo estuvo suspendido: no es una caída.
                if (previous != DateTime.MinValue && (DateTime.UtcNow - previous).TotalSeconds > interval + 30)
                {
                    lock (gate) { detector.Interrupt(previous, false); FlushMinute(); }
                    settle = DateTime.UtcNow.AddSeconds(30);
                }
                previous = DateTime.UtcNow;
                // Durante un test de velocidad la latencia sube por culpa nuestra.
                paused = Velocidad.Running;
                if (!paused)
                {
                    var m = Probe();
                    if (!Velocidad.Running)
                    {
                        // Al arrancar o reanudar, la red tarda unos segundos en estar lista.
                        if (m.Link && m.Reachable) settle = DateTime.MinValue;
                        if (m.Time > settle) lock (gate) Record(m);
                    }
                }
            }
            catch (Exception e) { Programa.Log(e); }
            int rest = interval * 1000 - (int)watch.ElapsedMilliseconds;
            if (rest > 0) stop.WaitOne(rest);
        }
    }

    void Record(Muestra m)
    {
        if (network == null) return;
        var start = new DateTime(m.Time.Year, m.Time.Month, m.Time.Day, m.Time.Hour, m.Time.Minute, 0, DateTimeKind.Utc);
        if (start != minuteStart) { FlushMinute(); minuteStart = start; if (detector.Open != null) SaveOpen(); }
        minute.Add(m);
        last = m;
        detector.Add(m);
        if (m.Link && m.Reachable && detector.Open == null && DateTime.UtcNow - normalTime > TimeSpan.FromHours(6)) { normalTime = DateTime.UtcNow; CaptureRoute(null); }
    }

    // Guarda la ruta en el incidente, o como referencia si no se indica ninguno. Va aparte porque tarda unos segundos.
    void CaptureRoute(Incidente i)
    {
        string where = network;
        new Thread(() =>
        {
            try
            {
                var route = Red.Trace(targets[0]);
                lock (gate)
                {
                    if (network != where) return;
                    if (i == null) { normalRoute = route; return; }
                    i.Route = route;
                    if (detector.Open == i) SaveOpen();
                }
            }
            catch (Exception e) { Programa.Log(e); }
        }) { IsBackground = true }.Start();
    }

    Muestra Probe()
    {
        var m = new Muestra { Time = DateTime.UtcNow, Targets = new double?[targets.Length] };
        var gateway = Identify();
        m.Link = signature != null;
        if (!m.Link) return m;

        var tasks = targets.Select((ip, i) => Task.Run(() => { m.Targets[i] = Red.PingOnce(ip, 2000); })).ToList();
        if (gateway != null) tasks.Add(Task.Run(() => { m.Gateway = Red.PingOnce(gateway, 2000); }));
        Task.WaitAll(tasks.ToArray());

        // Algunas redes de empresa bloquean el ping: antes de dar internet por caído se prueba una conexión web.
        if (m.Targets.All(t => t == null))
        {
            var web = targets.Take(2).Select(ip => Task.Run(() => Connect(ip))).ToArray();
            Task.WaitAll(web);
            m.Tcp = web.Select(t => t.Result).Min();
        }
        // Con el ping del router bloqueado, ARP dice si sigue ahí. Va al final, y solo si hay un problema o aún no
        // se sabe si contesta, porque hace perder los paquetes que salgan a la vez, también los de otros programas.
        if (gateway != null && m.Gateway == null && !detector.GatewayAnswers && (!m.Reachable || !detector.ArpAnswers || Detector.Fastest(m) > highMs))
        {
            string mac;
            m.Arp = Red.Arp(gateway, out mac);
        }
        if (m.Reachable && (detector.DnsTrouble || round++ % 3 == 0))
        {
            var servers = Red.DnsServers();
            if (servers.Length > 0)
            {
                dnsServers = string.Join(", ", servers.Select(s => s.ToString()));
                m.Dns = Red.Resolves(servers);
            }
        }
        return m;
    }

    static double? Connect(IPAddress ip)
    {
        try
        {
            using (var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp))
            {
                var watch = Stopwatch.StartNew();
                var pending = s.BeginConnect(ip, 443, null, null);
                using (var done = pending.AsyncWaitHandle)
                    if (!done.WaitOne(2000)) return null;
                s.EndConnect(pending);
                return Math.Round(watch.Elapsed.TotalMilliseconds);
            }
        }
        catch (SocketException) { return null; }
    }

    // Devuelve el router y, si cambió la red, cierra lo pendiente de la anterior.
    IPAddress Identify()
    {
        var nic = Red.ActiveNic();
        if (nic == null) { signature = null; return null; }
        var ip = nic.GetIPProperties();
        var gateway = Red.GatewayOf(nic);
        string now = nic.Id + "|" + gateway + "|" + string.Join(",", ip.UnicastAddresses.Select(u => u.Address.ToString()));
        if (now == signature) return gateway;

        string id = null;
        if (gateway != null) Red.Arp(gateway, out id);
        // Sin dirección física aún no se sabe qué red es; se reintenta en la próxima ronda.
        if (id == null && gateway != null) { if (network == null) signature = null; else signature = ""; return gateway; }
        if (id == null) id = "sin-router-" + nic.Name.Replace(',', ' ').Replace(';', ' ');
        signature = now;
        if (id == network) return gateway;

        lock (gate)
        {
            if (network != null) { detector.Interrupt(last == null ? DateTime.UtcNow : last.Time, true); FlushMinute(); }
            network = id;
            normalRoute = null;
            normalTime = DateTime.MinValue;
            if (!names.ContainsKey(id)) { names[id] = DefaultName(nic, gateway); SaveNames(); }
        }
        return gateway;
    }

    static string DefaultName(NetworkInterface nic, IPAddress gateway)
    {
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
        {
            Dictionary<string, object> wifi;
            if (Wifi.Read().TryGetValue(nic.Id.Trim('{', '}').ToLowerInvariant(), out wifi)) return (string)wifi["ssid"];
        }
        return gateway == null ? nic.Name : "Red " + gateway;
    }

    // ---------- Archivos ----------

    void FlushMinute()
    {
        if (minute.Count == 0) return;
        var ok = minute.Where(m => m.Link && m.Reachable).ToList();
        int lost = detector.BestLost(minute);
        var fast = ok.Select(m => Detector.Fastest(m)).ToList();
        // Fecha UTC, red, muestras, sin internet, perdidas, mediana, peor, mediana del router
        string line = string.Join(",", minuteStart.ToString("yyyy-MM-ddTHH:mm"), network, minute.Count, minute.Count - ok.Count, lost,
            Number(detector.BestMedian(minute)), Number(fast.Max()), Number(Detector.Median(minute.Select(m => m.Gateway)))) + Environment.NewLine;
        Append("minutos-" + minuteStart.ToString("yyyy-MM") + ".csv", line);
        minute.Clear();
    }

    static string Number(double? v) { return v == null ? "" : v.Value.ToString("0", CultureInfo.InvariantCulture); }

    void Append(string name, string text)
    {
        try { File.AppendAllText(Path.Combine(folder, name), text); storageError = null; }
        catch (Exception e) { storageError = e.Message; Programa.Log(e); }
    }

    void SaveNames() { Save("redes.json", names); }

    // Se escribe aparte y se sustituye de una vez, para no perder lo anterior si se va la luz a mitad.
    bool Save(string name, object data)
    {
        string file = Path.Combine(folder, name), draft = file + ".nuevo";
        try
        {
            File.WriteAllText(draft, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(data));
            if (File.Exists(file)) File.Replace(draft, file, null); else File.Move(draft, file);
            return true;
        }
        catch (Exception e) { storageError = e.Message; Programa.Log(e); return false; }
    }

    T Load<T>(string name, T empty) where T : class
    {
        string file = Path.Combine(folder, name);
        if (!File.Exists(file)) return empty;
        try { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<T>(File.ReadAllText(file)) ?? empty; }
        catch (Exception e)
        {
            Programa.Log(e);
            // Se aparta el archivo ilegible para que el próximo guardado no lo borre.
            try { File.Copy(file, file + ".ilegible", true); } catch (Exception x) { Programa.Log(x); }
            return empty;
        }
    }

    void SaveOpen()
    {
        string file = Path.Combine(folder, "abierto.json");
        try
        {
            if (detector.Open == null) { File.Delete(file); return; }
            detector.Open.End = last == null || last.Time < detector.Open.Start ? DateTime.UtcNow : last.Time;
            File.WriteAllText(file, Serialize(detector.Open));
        }
        catch (Exception e) { storageError = e.Message; Programa.Log(e); }
    }

    // Si la aplicación se cerró de golpe, el incidente se guarda hasta el último momento conocido.
    void RecoverOpen()
    {
        string file = Path.Combine(folder, "abierto.json");
        if (!File.Exists(file)) return;
        try
        {
            var i = Parse(File.ReadAllText(file));
            i.Truncated = true;
            Append("incidentes.jsonl", Serialize(i) + Environment.NewLine);
        }
        catch (Exception e) { Programa.Log(e); }
        try { File.Delete(file); } catch (Exception e) { Programa.Log(e); }
    }

    static string Serialize(Incidente i)
    {
        return new JavaScriptSerializer().Serialize(new
        {
            tipo = i.Kind, origen = i.Origin, inicio = i.Start.ToString("o"), fin = i.End.ToString("o"),
            peorMs = i.WorstMs, peorPerdida = Math.Round(i.WorstLoss, 1), interrumpido = i.Truncated, red = i.Network,
            detalle = i.Detail, ruta = i.Route, rutaNormal = i.Normal
        });
    }

    static Incidente Parse(string line)
    {
        var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(line);
        // Los incidentes guardados por versiones anteriores no tienen estos datos.
        object detail, route, normal;
        d.TryGetValue("detalle", out detail);
        d.TryGetValue("ruta", out route);
        d.TryGetValue("rutaNormal", out normal);
        return new Incidente
        {
            Detail = (string)detail, Route = route, Normal = normal,
            Kind = (string)d["tipo"], Origin = (string)d["origen"], Network = (string)d["red"], Truncated = (bool)d["interrumpido"],
            Start = Date(d["inicio"]), End = Date(d["fin"]),
            WorstMs = d["peorMs"] == null ? (double?)null : Convert.ToDouble(d["peorMs"]), WorstLoss = Convert.ToDouble(d["peorPerdida"])
        };
    }

    static DateTime Date(object s) { return DateTime.Parse((string)s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind); }

    // ---------- Consultas ----------

    static long Ms(DateTime t) { return (long)(t - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

    static string Key(Incidente i) { return i.Network + "|" + i.Kind + "|" + Ms(i.Start); }

    object View(Incidente i, bool open)
    {
        Nota note;
        notes.TryGetValue(Key(i), out note);
        return new { id = Key(i), note = note, detail = i.Detail, route = i.Route, normal = i.Normal, kind = i.Kind, origin = i.Origin, start = Ms(i.Start), end = Ms(i.End), worstMs = i.WorstMs, worstLoss = Math.Round(i.WorstLoss, 1), truncated = i.Truncated, open = open };
    }

    public object Now()
    {
        lock (gate)
        {
            var open = detector.Open;
            if (open != null) open.End = DateTime.UtcNow;
            return new
            {
                network = network, names = names, contracts = contracts, months = Months(), started = Ms(started), paused = paused, error = storageError,
                interval = interval, highMs = highMs, highLoss = highLoss, targets = targets.Select(t => t.ToString()).ToArray(),
                last = last == null ? null : new { time = Ms(last.Time), ms = Detector.Fastest(last), gateway = last.Gateway, arp = last.Arp != null || (detector.ArpAnswers && last.Reachable), ok = last.Link && last.Reachable },
                open = open == null ? null : View(open, true)
            };
        }
    }

    // Meses con datos, del más reciente al más antiguo.
    string[] Months()
    {
        return Directory.GetFiles(folder, "minutos-*.csv").Select(f => Path.GetFileNameWithoutExtension(f).Substring(8)).OrderByDescending(m => m).ToArray();
    }

    public class Nota { public string ticket, contacto, texto; }
    public class Contrato { public string proveedor, numero; public double? disponibilidad; }

    static string Clean(string s, int max, string what)
    {
        s = (s ?? "").Trim();
        if (s.Length > max) throw new UserError(what + " admite hasta " + max + " caracteres.");
        return s;
    }

    public void Annotate(string id, Nota note)
    {
        note.ticket = Clean(note.ticket, 60, "El ticket");
        note.contacto = Clean(note.contacto, 80, "El contacto");
        note.texto = Clean(note.texto, 1000, "La nota");
        lock (gate)
        {
            var parts = (id ?? "").Split((char)124);
            if (parts.Length != 3 || !names.ContainsKey(parts[0])) throw new UserError("Ese incidente no existe.");
            Nota before;
            notes.TryGetValue(id, out before);
            if (note.ticket + note.contacto + note.texto == "") notes.Remove(id); else notes[id] = note;
            if (Save("notas.json", notes)) return;
            if (before == null) notes.Remove(id); else notes[id] = before;
            throw new UserError("No se pudo guardar la nota: " + storageError);
        }
    }

    public void SetContract(string id, Contrato contract)
    {
        contract.proveedor = Clean(contract.proveedor, 60, "El proveedor");
        contract.numero = Clean(contract.numero, 60, "El número de contrato");
        if (contract.disponibilidad < 50 || contract.disponibilidad > 100) throw new UserError("La disponibilidad debe estar entre 50 y 100 %.");
        lock (gate)
        {
            if (id == null || !names.ContainsKey(id)) throw new UserError("Esa red no existe.");
            Contrato before;
            contracts.TryGetValue(id, out before);
            contracts[id] = contract;
            if (Save("contratos.json", contracts)) return;
            if (before == null) contracts.Remove(id); else contracts[id] = before;
            throw new UserError("No se pudo guardar el contrato: " + storageError);
        }
    }

    public void Rename(string id, string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || name.Length > 60) throw new UserError("El nombre debe tener entre 1 y 60 caracteres.");
        lock (gate)
        {
            if (id == null || !names.ContainsKey(id)) throw new UserError("Esa red no existe.");
            names[id] = name;
            SaveNames();
        }
    }

    class Minuto
    {
        public DateTime Time;
        public int Samples, Down, Lost;
        public double? Ms, Max, Gateway;
    }

    public object Query(string id, int hours)
    {
        var now = DateTime.UtcNow;
        return Query(id, now.AddHours(-Math.Max(1, Math.Min(24 * 366, hours))), now);
    }

    // Mes natural en hora local, con el formato AAAA-MM. El mes en curso llega hasta ahora.
    public object QueryMonth(string id, string month)
    {
        DateTime first;
        if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out first)) throw new UserError("Ese mes no es válido.");
        DateTime now = DateTime.UtcNow, end = first.AddMonths(1).ToUniversalTime();
        if (first.ToUniversalTime() >= now) throw new UserError("Ese mes todavía no ha empezado.");
        return Query(id, first.ToUniversalTime(), end < now ? end : now);
    }

    object Query(string id, DateTime from, DateTime to)
    {
        double hours = (to - from).TotalHours;
        var minutes = new List<Minuto>();
        var incidents = new List<Incidente>();
        Incidente open = null;
        object[] views;
        lock (gate)
        {
            for (var month = new DateTime(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
                ReadMinutes(Path.Combine(folder, "minutos-" + month.ToString("yyyy-MM") + ".csv"), id, from, to, minutes);
            string file = Path.Combine(folder, "incidentes.jsonl");
            if (File.Exists(file))
                foreach (var line in File.ReadLines(file))
                {
                    // Una línea a medio escribir por un apagón no debe ocultar el resto.
                    try { var i = Parse(line); if (i.Network == id && i.End > from && i.Start < to) incidents.Add(i); }
                    catch (Exception) { }
                }
            if (detector.Open != null && detector.Open.Network == id && detector.Open.Start < to) { open = detector.Open; open.End = DateTime.UtcNow; incidents.Add(open); }
            views = incidents.OrderByDescending(i => i.Start).Take(2000).Select(i => View(i, i == open)).ToArray();
        }

        Func<string, string, double> seconds = (kind, origin) => incidents.Where(i => i.Kind == kind && i.Origin == origin)
            .Sum(i => ((i.End > to ? to : i.End) - (i.Start < from ? from : i.Start)).TotalSeconds);
        double watched = minutes.Sum(m => m.Samples) * (double)interval;
        double provider = seconds("caida", "proveedor"), unknown = seconds("caida", "desconocido");
        double own = seconds("caida", "local") + seconds("caida", "equipo");
        // Las rondas tardan más durante un corte, así que el tiempo vigilado nunca puede ser menor que los cortes.
        watched = Math.Max(watched, provider + unknown + own);
        double judged = watched - own;
        var latencies = minutes.Where(m => m.Ms != null).Select(m => m.Ms.Value).OrderBy(v => v).ToArray();
        int samples = minutes.Sum(m => m.Samples);
        int answered = samples - minutes.Sum(m => m.Down);

        int size = Math.Max(1, (int)Math.Ceiling(hours * 60 / 480.0));
        var points = minutes.GroupBy(m => Ms(m.Time) / (size * 60000L)).OrderBy(g => g.Key).Select(g => new
        {
            t = g.Key * size * 60000L,
            ms = Detector.Median(g.Select(m => m.Ms)),
            max = g.Max(m => m.Max),
            gateway = Detector.Median(g.Select(m => m.Gateway)),
            loss = Math.Round(100.0 * g.Sum(m => m.Lost) / Math.Max(1, g.Sum(m => m.Samples)), 1)
        }).ToArray();

        return new
        {
            from = Ms(from), to = Ms(to), bucket = size, points = points,
            incidents = views,
            summary = new
            {
                watched = watched,
                availability = judged > 0 ? (double?)(100 * (judged - provider - unknown) / judged) : null,
                outages = incidents.Count(i => i.Kind == "caida" && i.Origin == "proveedor"), outageSeconds = provider,
                unknown = incidents.Count(i => i.Kind == "caida" && i.Origin == "desconocido"), unknownSeconds = unknown,
                own = incidents.Count(i => i.Kind == "caida" && (i.Origin == "local" || i.Origin == "equipo")), ownSeconds = own,
                slow = incidents.Count(i => i.Kind == "latencia" || i.Kind == "perdida"),
                dns = incidents.Count(i => i.Kind == "dns"), dnsSeconds = seconds("dns", "dns"),
                median = latencies.Length == 0 ? (double?)null : latencies[latencies.Length / 2],
                p95 = latencies.Length == 0 ? (double?)null : latencies[(int)(latencies.Length * 0.95)],
                // Pérdida mientras había internet; las caídas ya se cuentan aparte.
                loss = answered <= 0 ? (double?)null : Math.Round(100.0 * minutes.Sum(m => Math.Max(0, m.Lost - m.Down)) / answered, 2)
            }
        };
    }

    static void ReadMinutes(string file, string id, DateTime from, DateTime to, List<Minuto> into)
    {
        if (!File.Exists(file)) return;
        foreach (var line in File.ReadLines(file))
        {
            var c = line.Split(',');
            DateTime time;
            int samples, down, lost;
            if (c.Length != 8 || c[1] != id) continue;
            if (!DateTime.TryParseExact(c[0], "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time) || time < from || time >= to) continue;
            if (!int.TryParse(c[2], out samples) || !int.TryParse(c[3], out down) || !int.TryParse(c[4], out lost)) continue;
            into.Add(new Minuto { Time = time, Samples = samples, Down = down, Lost = lost, Ms = Optional(c[5]), Max = Optional(c[6]), Gateway = Optional(c[7]) });
        }
    }

    static double? Optional(string s)
    {
        double v;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? (double?)v : null;
    }
}
