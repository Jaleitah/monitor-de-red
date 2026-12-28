using System;
using System.Collections.Generic;
using System.Linq;

// Pasa cortes simulados por el detector. Se ejecuta con pruebas\probar.bat.
static class PruebasDetector
{
    static readonly DateTime T0 = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);
    static int failures;

    class Escena
    {
        public readonly List<Incidente> Done = new List<Incidente>();
        public readonly Detector D = new Detector(100, 5);
        public int N;
        public Escena() { D.Closed = i => Done.Add(i); }
        public DateTime Now { get { return T0.AddSeconds(N * 5); } }
        public Escena Add(int count, Func<int, Muestra> make)
        {
            for (int i = 0; i < count; i++) { var m = make(i); m.Time = Now; N++; D.Add(m); }
            return this;
        }
        public Escena Ok(int count) { return Add(count, i => M(1, 20, 22, 25)); }
    }

    static Muestra M(double? gateway, params double?[] targets) { return new Muestra { Link = true, Gateway = gateway, Targets = targets }; }

    // Router con el ping bloqueado que contesta por ARP.
    static Muestra A(double? arp, params double?[] targets) { return new Muestra { Link = true, Arp = arp, Targets = targets }; }

    static Muestra N(bool? dns) { var m = M(1, 20, 22, 25); m.Dns = dns; return m; }

    static void Check(string name, Escena e, params string[] expected)
    {
        var got = e.Done.Select(i => i.Kind + " " + i.Origin + " " + (int)(i.End - i.Start).TotalSeconds + "s" + (i.Truncated ? " cortado" : ""))
            .Concat(e.D.Open == null ? new string[0] : new[] { "abierto " + e.D.Open.Kind + " " + e.D.Open.Origin }).ToArray();
        bool ok = got.SequenceEqual(expected);
        if (!ok) failures++;
        Console.WriteLine((ok ? "BIEN   " : "FALLO  ") + name + (ok ? "" : "\n         esperado: " + string.Join(" | ", expected) + "\n         obtenido: " + string.Join(" | ", got)));
    }

    static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Check("red sana durante una hora", new Escena().Ok(720));
        Check("cae el proveedor un minuto", new Escena().Ok(50).Add(12, i => M(1, null, null, null)).Ok(50), "caida proveedor 60s");
        Check("cae el router", new Escena().Ok(50).Add(12, i => M(null, null, null, null)).Ok(50), "caida local 60s");
        Check("el equipo se desconecta", new Escena().Ok(50).Add(6, i => new Muestra { Link = false, Targets = new double?[3] }).Ok(50), "caida equipo 30s");
        Check("una ronda perdida no es una caída", new Escena().Ok(50).Add(1, i => M(1, null, null, null)).Ok(80));
        Check("corte que parpadea cuenta como uno", new Escena().Ok(50).Add(9, i => i == 4 ? M(1, 20, 22, 25) : M(1, null, null, null)).Ok(50), "caida proveedor 45s");
        Check("router que nunca contesta", new Escena().Add(50, i => M(null, 20, 22, 25)).Add(6, i => M(null, null, null, null)).Add(50, i => M(null, 20, 22, 25)), "caida desconocido 30s");
        Check("router sin ping: cae el proveedor", new Escena().Add(50, i => A(9, 20, 22, 25)).Add(6, i => A(12, null, null, null)).Add(50, i => A(9, 20, 22, 25)), "caida proveedor 30s");
        Check("router sin ping: cae el router", new Escena().Add(50, i => A(9, 20, 22, 25)).Add(6, i => A(null, null, null, null)).Add(50, i => A(9, 20, 22, 25)), "caida local 30s");
        Check("router sin ping: un ARP perdido en la caída", new Escena().Add(50, i => A(9, 20, 22, 25)).Add(6, i => A(i == 1 ? (double?)null : 12, null, null, null)).Add(50, i => A(9, 20, 22, 25)), "caida proveedor 30s");
        Check("router sin ping: latencia del proveedor", new Escena().Add(50, i => A(9, 20, 22, 25)).Add(60, i => A(12, 300, 310, 320)).Add(50, i => A(9, 20, 22, 25)), "latencia proveedor 300s");
        Check("router sin ping: latencia con ARP lento", new Escena().Add(50, i => A(9, 20, 22, 25)).Add(60, i => A(280, 300, 310, 320)).Add(50, i => A(9, 20, 22, 25)), "latencia desconocido 300s");
        Check("sede que bloquea el ping", new Escena().Add(200, i => { var m = M(null, null, null, null); m.Tcp = 30; return m; }));
        Check("ping bloqueado y caída real", new Escena().Add(50, i => { var m = M(1, null, null, null); m.Tcp = 30; return m; }).Add(6, i => M(1, null, null, null)).Add(50, i => { var m = M(1, null, null, null); m.Tcp = 30; return m; }), "caida proveedor 30s");
        Check("falla solo un destino", new Escena().Ok(50).Add(200, i => M(1, null, 22, 25)));
        Check("un destino lento", new Escena().Ok(50).Add(200, i => M(1, 400, 22, 25)));
        Check("pico de 20 segundos no avisa", new Escena().Ok(50).Add(4, i => M(1, 300, 310, 320)).Ok(50));
        Check("latencia alta del proveedor", new Escena().Ok(50).Add(60, i => M(1, 300, 310, 320)).Ok(50), "latencia proveedor 300s");
        Check("latencia alta de la red local", new Escena().Ok(50).Add(60, i => M(250, 300, 310, 320)).Ok(50), "latencia local 300s");
        Check("pérdida del proveedor", new Escena().Ok(60).Add(60, i => i % 5 == 0 ? M(1, null, null, 25).With(i % 10 == 0) : M(1, 20, 22, 25)).Ok(60), "perdida proveedor 250s");
        Check("latencia que acaba en caída", new Escena().Ok(50).Add(30, i => M(1, 300, 310, 320)).Add(12, i => M(1, null, null, null)).Ok(50), "latencia proveedor 150s", "caida proveedor 60s");

        var s = new Escena().Ok(50).Add(6, i => M(1, null, null, null));
        s.D.Interrupt(s.Now, false);
        Check("el equipo se suspende en plena caída", s.Ok(50), "caida proveedor 30s cortado");
        // El DNS se comprueba una de cada tres rondas, y en todas mientras falla.
        Check("fallo de DNS", new Escena().Add(50, i => N(i % 3 == 0 ? (bool?)true : null)).Add(12, i => N(false)).Add(50, i => N(i < 2 || i % 3 == 0 ? (bool?)true : null)), "dns dns 60s");
        Check("una consulta DNS perdida no avisa", new Escena().Add(50, i => N(true)).Add(1, i => N(false)).Add(50, i => N(true)));
        Check("DNS que nunca contesta", new Escena().Add(100, i => N(false)));
        Check("DNS que parpadea cuenta como uno", new Escena().Add(50, i => N(true)).Add(9, i => N(i == 4)).Add(50, i => N(true)), "dns dns 45s");
        Check("fallo de DNS que acaba en caída", new Escena().Add(50, i => N(true)).Add(6, i => N(false)).Add(12, i => M(1, null, null, null)).Add(50, i => N(true)), "dns dns 30s", "caida proveedor 60s");
        Check("latencia alta y luego fallo de DNS", new Escena().Add(50, i => N(true)).Add(30, i => M(1, 300, 310, 320)).Add(12, i => N(false)).Add(50, i => N(true)), "latencia proveedor 150s", "dns dns 60s");
        Check("router sin ping: ARP solo en las rondas lentas", new Escena().Add(50, i => A(i == 0 ? (double?)9 : null, 20, 22, 25)).Add(60, i => A(12, 300, 310, 320)).Add(50, i => A(null, 20, 22, 25)), "latencia proveedor 300s");
        Check("router sin ping: ARP solo en la caída", new Escena().Add(50, i => A(i == 0 ? (double?)9 : null, 20, 22, 25)).Add(6, i => A(null, null, null, null)).Add(50, i => A(null, 20, 22, 25)), "caida local 30s");
        Check("caída en curso", new Escena().Ok(50).Add(6, i => M(1, null, null, null)), "abierto caida proveedor");

        Console.WriteLine(failures == 0 ? "Todas las pruebas pasan." : failures + " pruebas fallan.");
        return failures;
    }

    // Una de cada dos veces se pierden todos los destinos en la misma ronda.
    static Muestra With(this Muestra m, bool all) { if (all) m.Targets[2] = null; return m; }
}
