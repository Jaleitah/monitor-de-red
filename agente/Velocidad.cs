using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

// Test de velocidad propio: varias conexiones en paralelo contra un servidor HTTP,
// midiendo a la vez cuánto sube el ping con la línea ocupada (bufferbloat).
class Velocidad
{
    const int Connections = 6;
    const double Seconds = 10, WarmUp = 2;
    const int UploadSize = 10000000;

    // Parte de los bytes que envía el adaptador que son datos: el resto son cabeceras Ethernet, IP, TCP y TLS.
    const double Payload = 0.962;

    // El monitor hace una pausa mientras tanto: la línea saturada falsearía sus datos.
    public static volatile bool Running;

    readonly List<Servidor> servers;
    Servidor server;
    readonly Action<object> send;
    readonly Func<bool> stopping;
    readonly List<HttpWebRequest> open = new List<HttpWebRequest>();
    long total;
    volatile bool finished;
    volatile string failure;
    volatile bool rejected;

    public Velocidad(List<Servidor> servers, Action<object> send, Func<bool> stopping)
    {
        this.servers = servers;
        this.send = send;
        this.stopping = stopping;
    }

    // Devuelve el resultado, o null si el navegador canceló.
    public Dictionary<string, object> Run()
    {
        for (int i = 0; ; i++)
        {
            server = servers[i];
            try
            {
                var result = Test();
                // Los de reserva pueden estar lejos: un resultado bajo no demuestra que falle la línea.
                if (result != null) result["fallback"] = i > 0;
                return result;
            }
            catch (ServerError e)
            {
                if (i + 1 >= servers.Count) throw new UserError(e.Message + " No quedan más servidores: espera unos minutos y repite el test.");
                send(new { notice = e.Message + " Se repite con " + servers[i + 1].Name + "." });
            }
        }
    }

    Dictionary<string, object> Test()
    {
        var target = Red.Resolve("1.1.1.1");
        send(new { phase = "idle" });
        var idle = new List<double>();
        for (int i = 0; i < 15 && !stopping(); i++)
        {
            double? ms = Red.PingOnce(target, 1000);
            if (ms != null) idle.Add(ms.Value);
            Thread.Sleep(100);
        }
        double? idlePing = Median(idle);
        send(new { idlePing = idlePing, jitter = Jitter(idle) });

        var down = Measure("down", target);
        if (stopping()) return null;
        var up = Measure("up", target);
        if (stopping()) return null;
        return new Dictionary<string, object>
        {
            { "server", server.Name }, { "idlePing", idlePing }, { "jitter", Jitter(idle) }, { "down", down }, { "up", up }
        };
    }

    object Measure(string phase, IPAddress target)
    {
        send(new { phase = phase });
        total = 0;
        finished = false;
        failure = null;
        rejected = false;
        var nic = phase == "up" ? Red.ActiveNic() : null;
        long nicAtWarmUp = 0, nicEnd = 0;
        var workers = new List<Thread>();
        for (int i = 0; i < Connections; i++)
        {
            var t = new Thread(() => Work(phase == "down"));
            t.IsBackground = true;
            t.Start();
            workers.Add(t);
        }

        var pings = new List<double>();
        var pinger = new Thread(() =>
        {
            Thread.Sleep((int)(WarmUp * 1000));
            while (!finished)
            {
                double? ms = Red.PingOnce(target, 2000);
                if (ms != null && !finished) lock (pings) pings.Add(ms.Value);
                Thread.Sleep(150);
            }
        });
        pinger.IsBackground = true;
        pinger.Start();

        var watch = Stopwatch.StartNew();
        long previous = 0, atWarmUp = 0;
        double previousTime = 0, warmTime = 0;
        try
        {
            while (watch.Elapsed.TotalSeconds < Seconds && !stopping())
            {
                Thread.Sleep(250);
                long now = Interlocked.Read(ref total);
                double time = watch.Elapsed.TotalSeconds;
                if (warmTime == 0 && time >= WarmUp) { warmTime = time; atWarmUp = now; nicAtWarmUp = SentBytes(nic); }
                send(new { t = Math.Round(time, 2), mbps = Math.Round(Mbps(now - previous, time - previousTime), 2) });
                previous = now;
                previousTime = time;
                // Si el servidor rechaza conexiones a mitad, la media saldría baja sin ser culpa de la línea.
                if (rejected) throw new ServerError(server.Name + " ha limitado las pruebas por hacer muchas seguidas.");
                if (now == 0 && time > 6) throw new ServerError(server.Name + " no responde.");
            }
            nicEnd = SentBytes(nic);
        }
        finally
        {
            finished = true;
            lock (open) foreach (var r in open.ToArray()) r.Abort();
        }
        foreach (var w in workers) w.Join(2000);
        double seconds = previousTime - warmTime;
        double average = warmTime > 0 && seconds > 0 ? Mbps(previous - atWarmUp, seconds) : 0;
        // Al subir, Windows acepta datos que aún no han salido. Lo que de verdad envió el adaptador pone el tope.
        if (nicEnd > nicAtWarmUp && average > 0) average = Math.Min(average, Mbps((long)((nicEnd - nicAtWarmUp) * Payload), seconds));
        if (!stopping() && average <= 0) throw new UserError("La medición se interrumpió antes de terminar." + (failure == null ? "" : " Detalle: " + failure));
        double? loaded;
        lock (pings) loaded = Median(pings);
        return new { mbps = Math.Round(average, 2), loadedPing = loaded, megabytes = Math.Round(previous / 1e6, 1) };
    }

    static long SentBytes(System.Net.NetworkInformation.NetworkInterface nic)
    {
        try { return nic == null ? 0 : nic.GetIPStatistics().BytesSent; }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return 0; }
    }

    void Work(bool download)
    {
        var buffer = new byte[65536];
        // Datos al azar para que nada pueda comprimirlos por el camino.
        if (!download) new Random(Guid.NewGuid().GetHashCode()).NextBytes(buffer);
        while (!finished)
        {
            HttpWebRequest r = null;
            try
            {
                string url = download ? server.DownUrl : server.UpUrl;
                r = (HttpWebRequest)WebRequest.Create(url + (url.Contains("?") ? "&" : "?") + "r=" + Guid.NewGuid().ToString("N"));
                r.Timeout = 8000;
                r.ReadWriteTimeout = 8000;
                r.UserAgent = "DiagnosticoRed/1.0";
                lock (open) open.Add(r);
                if (!download)
                {
                    r.Method = "POST";
                    r.ContentType = "application/octet-stream";
                    r.AllowWriteStreamBuffering = false;
                    r.ContentLength = UploadSize;
                    using (var s = r.GetRequestStream())
                        for (int sent = 0; sent < UploadSize && !finished; )
                        {
                            int n = Math.Min(buffer.Length, UploadSize - sent);
                            s.Write(buffer, 0, n);
                            sent += n;
                            Interlocked.Add(ref total, n);
                        }
                }
                using (var response = r.GetResponse())
                using (var s = response.GetResponseStream())
                {
                    int n;
                    while (!finished && (n = s.Read(buffer, 0, buffer.Length)) > 0)
                        if (download) Interlocked.Add(ref total, n);
                    if (finished) r.Abort();
                }
            }
            catch (Exception e)
            {
                if (finished) return;
                failure = e.Message;
                var web = e as WebException;
                var reply = web == null ? null : web.Response as HttpWebResponse;
                if (reply != null)
                {
                    int code = (int)reply.StatusCode;
                    reply.Close();
                    // 429 y 403: el servidor pide parar. Insistir solo alarga el bloqueo.
                    if (code == 429 || code == 403) { rejected = true; return; }
                }
                Thread.Sleep(300);
            }
            finally { if (r != null) lock (open) open.Remove(r); }
        }
    }

    static double Mbps(long bytes, double seconds) { return bytes * 8 / 1e6 / seconds; }

    static double? Median(List<double> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted[sorted.Length / 2];
    }

    static double? Jitter(List<double> values)
    {
        if (values.Count < 2) return null;
        double sum = 0;
        for (int i = 1; i < values.Count; i++) sum += Math.Abs(values[i] - values[i - 1]);
        return Math.Round(sum / (values.Count - 1), 1);
    }
}

class Servidor
{
    public string Name, DownUrl, UpUrl;
}

class ServerError : Exception
{
    public ServerError(string message) : base(message) { }
}
