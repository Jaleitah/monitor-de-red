using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("Diagnóstico de red")]
[assembly: AssemblyVersion("1.0.0.0")]

// Servidor local: entrega la interfaz y ejecuta las pruebas que un navegador no puede hacer.
static class Programa
{
    static readonly string Folder = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string Token = NewToken();
    static readonly Dictionary<string, string> Files = new Dictionary<string, string>
    {
        { "/", "index.html" }, { "/estilo.css", "estilo.css" }, { "/app.js", "app.js" }, { "/diagnostico.js", "diagnostico.js" }, { "/monitor.js", "monitor.js" }, { "/comun.js", "comun.js" }
    };
    static readonly List<Servidor> servers = new List<Servidor>();
    static int speedRunning;
    static Monitor monitor;

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        int port;
        bool alerts = true, awake = false;
        try
        {
            var config = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(Folder, "config.json")));
            port = Convert.ToInt32(config["puerto"]);
            foreach (Dictionary<string, object> s in (System.Collections.IEnumerable)config["servidores"])
                servers.Add(new Servidor { Name = (string)s["nombre"], DownUrl = (string)s["urlDescarga"], UpUrl = (string)s["urlSubida"] });
            if (servers.Count == 0) throw new Exception("falta al menos un servidor.");

            var m = (Dictionary<string, object>)config["vigilancia"];
            var targets = ((System.Collections.IEnumerable)m["destinos"]).Cast<string>().ToArray();
            if (targets.Length == 0) throw new Exception("falta al menos un destino que vigilar.");
            monitor = new Monitor(Path.Combine(Folder, "datos"), targets, Convert.ToInt32(m["cadaSegundos"]), Convert.ToDouble(m["latenciaAltaMs"]), Convert.ToDouble(m["perdidaAltaPorcentaje"]));
            alerts = (bool)m["avisos"];
            awake = (bool)m["evitarSuspension"];
        }
        catch (Exception e) { return Fail("No se pudo leer config.json: " + e.Message); }

        string address = "http://localhost:" + port + "/";
        bool openBrowser = !args.Contains("--sin-navegador");
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        ServicePointManager.DefaultConnectionLimit = 32;
        ServicePointManager.Expect100Continue = false;
        ServicePointManager.UseNagleAlgorithm = false;
        ThreadPool.SetMinThreads(32, 32);

        var listener = new HttpListener();
        listener.Prefixes.Add(address);
        try { listener.Start(); }
        catch (HttpListenerException e)
        {
            // 183: la dirección ya está registrada, normalmente porque la aplicación ya está abierta.
            if (e.ErrorCode == 183 && openBrowser) { Process.Start(address); return 0; }
            return Fail("No se pudo abrir " + address + " (" + e.Message + ").\nCambia \"puerto\" en config.json e inténtalo de nuevo.");
        }

        new Thread(() => Listen(listener)) { IsBackground = true }.Start();
        var tray = new Bandeja(address, monitor, alerts);
        try { monitor.Start(); }
        catch (Exception e) { return Fail("No se pudo iniciar la vigilancia: " + e.Message); }
        // Continuo + sistema activo: la pantalla sí puede apagarse.
        if (awake) SetThreadExecutionState(0x80000001);
        if (openBrowser) Process.Start(address);
        Application.Run(tray);
        monitor.Stop();
        return 0;
    }

    static void Listen(HttpListener listener)
    {
        while (true)
        {
            var context = listener.GetContext();
            ThreadPool.QueueUserWorkItem(_ => Handle(context));
        }
    }

    public static void Log(Exception e)
    {
        try { File.AppendAllText(Path.Combine(Folder, "errores.log"), DateTime.Now.ToString("s") + " " + e + Environment.NewLine); }
        catch (Exception) { }
    }

    static int Fail(string message)
    {
        MessageBox.Show(message, "Diagnóstico de red", MessageBoxButtons.OK, MessageBoxIcon.Error);
        return 1;
    }

    static void Handle(HttpListenerContext c)
    {
        try
        {
            // Solo este equipo puede usar el agente.
            if (!c.Request.IsLocal) { Send(c, 403, "text/plain", "Solo se admite este equipo."); return; }
            string path = c.Request.Url.AbsolutePath;
            if (Files.ContainsKey(path)) { SendFile(c, Files[path]); return; }
            if (!path.StartsWith("/api/")) { Send(c, 404, "text/plain", "No existe."); return; }
            // La clave solo está en nuestra página, así que otras webs no pueden lanzar pruebas.
            if (c.Request.Headers["X-Clave"] != Token) { SendJson(c, 403, new { error = "La aplicación se reinició. Recarga la página." }); return; }
            Api(c, path);
        }
        catch (UserError e) { TrySendError(c, 400, e.Message); }
        catch (HttpListenerException) { }
        catch (IOException) { }
        catch (Exception e)
        {
            Log(e);
            TrySendError(c, 500, "Error inesperado: " + e.Message);
        }
        finally { try { c.Response.Close(); } catch (Exception) { } }
    }

    static void Api(HttpListenerContext c, string path)
    {
        var q = c.Request.QueryString;
        switch (path)
        {
            case "/api/estado": SendJson(c, 200, Red.Status()); break;
            case "/api/serie":
                int count;
                if (!int.TryParse(q["n"], out count)) count = 10;
                SendJson(c, 200, Red.PingSeries(q["host"], Math.Max(1, Math.Min(50, count))));
                break;
            case "/api/dns": SendJson(c, 200, Red.DnsCheck((q["servidores"] ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))); break;
            case "/api/web": SendJson(c, 200, Red.WebCheck()); break;
            case "/api/ping": Stream(c, (send, stopping) => Red.PingStream(q["host"], send, stopping)); break;
            case "/api/velocidad":
                // Dos tests a la vez se repartirían la línea y ambos darían mal.
                if (Interlocked.CompareExchange(ref speedRunning, 1, 0) != 0) throw new UserError("Ya hay un test de velocidad en marcha.");
                Velocidad.Running = true;
                try
                {
                    Stream(c, (send, stopping) =>
                    {
                        var result = new Velocidad(servers, send, stopping).Run();
                        if (result == null) return;
                        string problem = Historial.Add(result);
                        send(new { done = true, result = result, historyError = problem });
                    });
                }
                finally { Velocidad.Running = false; Interlocked.Exchange(ref speedRunning, 0); }
                break;
            case "/api/monitor": SendJson(c, 200, monitor.Now()); break;
            case "/api/registro":
                int hours;
                if (q["mes"] != null) { SendJson(c, 200, monitor.QueryMonth(q["red"], q["mes"])); break; }
                if (!int.TryParse(q["horas"], out hours)) hours = 24;
                SendJson(c, 200, monitor.Query(q["red"], hours));
                break;
            case "/api/nombrar":
                if (c.Request.HttpMethod != "POST") { SendJson(c, 405, new { error = "Método no admitido." }); break; }
                monitor.Rename(q["red"], q["nombre"]);
                SendJson(c, 200, new { ok = true });
                break;
            case "/api/nota":
                if (c.Request.HttpMethod != "POST") { SendJson(c, 405, new { error = "Método no admitido." }); break; }
                monitor.Annotate(q["id"], Body<Monitor.Nota>(c));
                SendJson(c, 200, new { ok = true });
                break;
            case "/api/contrato":
                if (c.Request.HttpMethod != "POST") { SendJson(c, 405, new { error = "Método no admitido." }); break; }
                monitor.SetContract(q["red"], Body<Monitor.Contrato>(c));
                SendJson(c, 200, new { ok = true });
                break;
            case "/api/escanear": SendJson(c, 200, Red.ScanWifi()); break;
            case "/api/historial": SendJson(c, 200, Historial.Read()); break;
            case "/api/borrar-historial":
                if (c.Request.HttpMethod != "POST") { SendJson(c, 405, new { error = "Método no admitido." }); break; }
                Historial.Clear();
                SendJson(c, 200, new { ok = true });
                break;
            default: SendJson(c, 404, new { error = "No existe." }); break;
        }
    }

    static T Body<T>(HttpListenerContext c) where T : class
    {
        if (c.Request.ContentLength64 < 0 || c.Request.ContentLength64 > 32768) throw new UserError("El texto es demasiado largo.");
        try
        {
            using (var reader = new StreamReader(c.Request.InputStream, Encoding.UTF8))
            {
                var data = new JavaScriptSerializer().Deserialize<T>(reader.ReadToEnd());
                if (data != null) return data;
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        throw new UserError("Los datos enviados no son válidos.");
    }

    // Envía un objeto JSON por línea. Si el navegador se va, "stopping" pasa a ser verdadero.
    static void Stream(HttpListenerContext c, Action<Action<object>, Func<bool>> work)
    {
        bool gone = false;
        Headers(c, "application/x-ndjson; charset=utf-8");
        c.Response.SendChunked = true;
        Action<object> send = o =>
        {
            if (gone) return;
            var bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(o) + "\n");
            try { c.Response.OutputStream.Write(bytes, 0, bytes.Length); c.Response.OutputStream.Flush(); }
            catch (HttpListenerException) { gone = true; }
        };
        try { work(send, () => gone); }
        catch (UserError e) { send(new { error = e.Message }); }
        catch (Exception e) { Log(e); send(new { error = "Error inesperado: " + e.Message }); }
    }

    static void SendFile(HttpListenerContext c, string name)
    {
        string text = File.ReadAllText(Path.Combine(Folder, "web", name), Encoding.UTF8);
        string type = name.EndsWith(".css") ? "text/css" : name.EndsWith(".js") ? "text/javascript" : "text/html";
        if (name == "index.html")
            text = text.Replace("{{CLAVE}}", Token).Replace("{{SERVIDOR}}", WebUtility.HtmlEncode(servers[0].Name));
        Send(c, 200, type, text);
    }

    static void SendJson(HttpListenerContext c, int status, object o)
    {
        Send(c, status, "application/json", new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(o));
    }

    static void Send(HttpListenerContext c, int status, string type, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        c.Response.StatusCode = status;
        Headers(c, type + "; charset=utf-8");
        c.Response.ContentLength64 = bytes.Length;
        c.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    static void Headers(HttpListenerContext c, string type)
    {
        c.Response.ContentType = type;
        c.Response.Headers["Cache-Control"] = "no-store";
        c.Response.Headers["X-Content-Type-Options"] = "nosniff";
        c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";
    }

    static void TrySendError(HttpListenerContext c, int status, string message)
    {
        try { SendJson(c, status, new { error = message }); } catch (Exception) { }
    }

    static string NewToken()
    {
        var bytes = new byte[24];
        using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", "");
    }
}
