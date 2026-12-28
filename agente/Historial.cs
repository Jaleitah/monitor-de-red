using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

// Guarda cada test de velocidad en historial.jsonl, una línea por test, junto a la red usada.
static class Historial
{
    static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "historial.jsonl");
    static readonly object Lock = new object();

    // Devuelve null, o el motivo por el que no se pudo guardar.
    public static string Add(Dictionary<string, object> result)
    {
        try
        {
            var entry = new Dictionary<string, object>(result);
            entry["date"] = DateTime.UtcNow.ToString("o");
            entry["network"] = Network();
            string line = new JavaScriptSerializer().Serialize(entry) + Environment.NewLine;
            lock (Lock) File.AppendAllText(FilePath, line);
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    static object Network()
    {
        var active = Red.Adapters().FirstOrDefault(a => (bool)a["active"]);
        if (active == null) return null;
        var wifi = active["wifi"] as Dictionary<string, object>;
        return new
        {
            type = active["type"],
            mbps = active["mbps"],
            ssid = wifi == null ? null : wifi["ssid"],
            bssid = wifi == null ? null : wifi["bssid"],
            band = wifi == null ? null : wifi["band"],
            signal = wifi == null ? null : wifi["signal"]
        };
    }

    // Los 200 más recientes, del más nuevo al más antiguo.
    public static object[] Read()
    {
        string[] lines;
        lock (Lock)
        {
            if (!File.Exists(FilePath)) return new object[0];
            lines = File.ReadAllLines(FilePath);
        }
        var entries = new List<object>();
        foreach (var line in lines.Reverse().Take(200))
        {
            // Una línea dañada (por ejemplo, por un apagón) no debe ocultar las demás.
            try { if (line.Trim() != "") entries.Add(new JavaScriptSerializer().DeserializeObject(line)); }
            catch (ArgumentException) { }
        }
        return entries.ToArray();
    }

    public static void Clear() { lock (Lock) File.Delete(FilePath); }
}
