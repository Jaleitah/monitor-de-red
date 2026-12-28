using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// Adaptadores, ping, DNS y acceso web.
static class Red
{
    // ---------- Adaptadores ----------

    public static object Status()
    {
        return new { computer = Environment.MachineName, adapters = Adapters() };
    }

    public static Dictionary<string, object>[] Adapters()
    {
        var wifi = Wifi.Read();
        var hardware = Hardware();
        int active = ActiveIndex();
        var adapters = new List<Dictionary<string, object>>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            bool isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            bool isEthernet = nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet
                || nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet;
            if (!isWifi && !isEthernet) continue;

            string id = nic.Id.Trim('{', '}').ToLowerInvariant();
            Dictionary<string, object> hw;
            hardware.TryGetValue(id, out hw);
            bool physical = hw != null && (bool)hw["physical"];
            var ip = nic.GetIPProperties();
            int index = -1;
            try { index = ip.GetIPv4Properties().Index; } catch (NetworkInformationException) { }
            // Los adaptadores virtuales solo interesan si son los que dan salida (por ejemplo, una VPN).
            if (!physical && index != active) continue;

            bool up = nic.OperationalStatus == OperationalStatus.Up;
            var a = new Dictionary<string, object>();
            a["name"] = nic.Name;
            a["description"] = nic.Description;
            a["type"] = isWifi ? "wifi" : "ethernet";
            a["physical"] = physical;
            a["up"] = up;
            a["active"] = up && index == active;
            a["mbps"] = up && nic.Speed > 0 ? nic.Speed / 1000000.0 : (double?)null;
            a["maxMbps"] = isEthernet && hw != null ? hw["maxMbps"] : null;
            a["fixedSpeed"] = isEthernet && hw != null && (bool)hw["fixedSpeed"];
            a["fullDuplex"] = hw != null ? hw["fullDuplex"] : null;
            a["mac"] = string.Join(":", nic.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
            a["ipv4"] = ip.UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).Select(u => u.Address.ToString()).ToArray();
            a["gateway"] = ip.GatewayAddresses.Select(g => g.Address).Where(g => g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any)).Select(g => g.ToString()).FirstOrDefault();
            a["dns"] = up ? ip.DnsAddresses.Where(d => !d.IsIPv6SiteLocal).Select(d => d.ToString()).ToArray() : new string[0];
            var stats = nic.GetIPStatistics();
            a["errors"] = stats.IncomingPacketsWithErrors + stats.OutgoingPacketsWithErrors;
            a["packets"] = stats.UnicastPacketsReceived + stats.UnicastPacketsSent;
            a["wifi"] = isWifi && wifi.ContainsKey(id) ? wifi[id] : null;
            adapters.Add(a);
        }
        return adapters.OrderByDescending(a => (bool)a["active"]).ThenByDescending(a => (bool)a["up"]).ToArray();
    }

    public static object ScanWifi()
    {
        Wifi.Scan();
        Thread.Sleep(4000);
        return new { ok = true };
    }

    static int ActiveIndex()
    {
        var nic = ActiveNic();
        try { return nic == null ? -2 : nic.GetIPProperties().GetIPv4Properties().Index; }
        catch (NetworkInformationException) { return -2; }
    }

    public static IPAddress GatewayOf(NetworkInterface nic)
    {
        return nic.GetIPProperties().GatewayAddresses.Select(g => g.Address).FirstOrDefault(g => g.AddressFamily == AddressFamily.InterNetwork && !g.Equals(IPAddress.Any));
    }

    // Adaptador que Windows usa para salir a internet. Conectar un socket UDP no envía nada.
    public static NetworkInterface ActiveNic()
    {
        try
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Connect(IPAddress.Parse("1.1.1.1"), 53);
                var local = ((IPEndPoint)s.LocalEndPoint).Address;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                    if (nic.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(local)))
                        return nic;
            }
        }
        catch (SocketException) { }
        catch (NetworkInformationException) { }
        return null;
    }

    // Dúplex y velocidad máxima admitida, que NetworkInterface no ofrece.
    static Dictionary<string, Dictionary<string, object>> Hardware()
    {
        var result = new Dictionary<string, Dictionary<string, object>>();
        try
        {
            using (var search = new ManagementObjectSearcher(@"root\StandardCimv2", "SELECT InterfaceGuid, HardwareInterface, FullDuplex FROM MSFT_NetAdapter"))
                using (var found = search.Get())
                foreach (ManagementObject o in found) using (o)
                {
                    var d = new Dictionary<string, object>();
                    d["physical"] = o["HardwareInterface"] != null && (bool)o["HardwareInterface"];
                    d["fullDuplex"] = o["FullDuplex"];
                    d["maxMbps"] = null;
                    d["fixedSpeed"] = false;
                    result[((string)o["InterfaceGuid"]).Trim('{', '}').ToLowerInvariant()] = d;
                }

            using (var search = new ManagementObjectSearcher(@"root\StandardCimv2", "SELECT InstanceID, RegistryValue, ValidRegistryValues FROM MSFT_NetAdapterAdvancedPropertySettingData WHERE RegistryKeyword = '*SpeedDuplex'"))
                using (var found = search.Get())
                foreach (ManagementObject o in found) using (o)
                {
                    string instance = ((string)o["InstanceID"]).ToLowerInvariant();
                    string id = result.Keys.FirstOrDefault(k => instance.Contains(k));
                    var valid = o["ValidRegistryValues"] as string[];
                    var current = o["RegistryValue"] as string[];
                    if (id == null || valid == null) continue;
                    int max = valid.Max(v => SpeedOf(v));
                    if (max > 0) result[id]["maxMbps"] = max;
                    result[id]["fixedSpeed"] = current != null && current.Length > 0 && current[0] != "0";
                }
        }
        catch (ManagementException) { }
        return result;
    }

    // Valores normalizados de la propiedad *SpeedDuplex.
    static int SpeedOf(string value)
    {
        switch (value)
        {
            case "1": case "2": return 10;
            case "3": case "4": return 100;
            case "5": case "6": return 1000;
            case "7": return 10000;
            case "2500": return 2500;
            case "5000": return 5000;
            default: return 0;
        }
    }

    // ---------- Ping ----------

    static readonly Regex HostName = new Regex(@"^(?=.{1,253}$)[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(\.[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*\.?$");

    public static IPAddress Resolve(string host)
    {
        host = (host ?? "").Trim();
        IPAddress ip;
        if (IPAddress.TryParse(host, out ip)) return ip;
        if (!HostName.IsMatch(host)) throw new UserError("Escribe una dirección IP o un nombre como google.com, sin http:// ni barras.");
        try
        {
            var all = Dns.GetHostAddresses(host);
            return all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? all.First();
        }
        catch (Exception) { throw new UserError("No se encontró ninguna dirección para «" + host + "»."); }
    }

    // Milisegundos, o null si no hubo respuesta.
    public static double? PingOnce(IPAddress ip, int timeout)
    {
        try
        {
            using (var p = new Ping())
            {
                var reply = p.Send(ip, timeout, new byte[32]);
                return reply.Status == IPStatus.Success ? (double?)reply.RoundtripTime : null;
            }
        }
        catch (PingException) { return null; }
    }

    [DllImport("iphlpapi.dll")]
    static extern int SendARP(int destination, int source, byte[] mac, ref int length);

    // Pregunta a un equipo de la red local por su dirección física. Contesta aunque tenga el ping bloqueado,
    // porque sin esa respuesta nadie podría enviarle datos. Si no contesta, tarda unos 3 segundos en darse por vencido.
    // Windows olvida la dirección mientras pregunta y pierde lo que se envíe a la vez: no usar junto a un ping.
    public static double? Arp(IPAddress ip, out string mac)
    {
        var bytes = new byte[6];
        int length = 6;
        var watch = Stopwatch.StartNew();
        bool ok = SendARP(BitConverter.ToInt32(ip.GetAddressBytes(), 0), 0, bytes, ref length) == 0 && length == 6;
        mac = ok ? BitConverter.ToString(bytes) : null;
        return ok ? (double?)Math.Round(watch.Elapsed.TotalMilliseconds) : null;
    }

    public static void PingStream(string host, Action<object> send, Func<bool> stopping)
    {
        var ip = Resolve(host);
        send(new { ip = ip.ToString() });
        while (!stopping())
        {
            var watch = Stopwatch.StartNew();
            double? ms = PingOnce(ip, 2000);
            send(new { ms = ms });
            int rest = 1000 - (int)watch.ElapsedMilliseconds;
            if (rest > 0) Thread.Sleep(rest);
        }
    }

    public static object PingSeries(string host, int count)
    {
        var ip = Resolve(host);
        var samples = new List<double?>();
        for (int i = 0; i < count; i++)
        {
            samples.Add(PingOnce(ip, 1000));
            // Si nada responde al principio, no merece la pena esperar a toda la serie.
            if (i == 4 && samples.All(s => s == null)) break;
            Thread.Sleep(100);
        }
        // Si es el router y no contesta al ping, se comprueba por ARP que esté encendido.
        bool arp = false;
        if (samples.All(s => s == null))
        {
            var nic = ActiveNic();
            string mac;
            arp = nic != null && ip.Equals(GatewayOf(nic)) && Arp(ip, out mac) != null;
        }
        return new { host = host, ip = ip.ToString(), samples = samples, arp = arp };
    }

    // Equipos por los que pasan los datos hasta el destino. Se piden todos los saltos a la vez para tener
    // la foto del momento: uno por uno, el corte podría terminar antes que la medida.
    public static object Trace(IPAddress target)
    {
        const int Max = 20;
        var address = new string[Max];
        var times = new double?[Max];
        var final = new bool[Max];
        var tasks = Enumerable.Range(0, Max).Select(i => System.Threading.Tasks.Task.Factory.StartNew(() =>
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using (var p = new Ping())
                    {
                        var watch = Stopwatch.StartNew();
                        var reply = p.Send(target, 1500, new byte[32], new PingOptions(i + 1, true));
                        double ms = watch.Elapsed.TotalMilliseconds;
                        if (reply.Status != IPStatus.Success && reply.Status != IPStatus.TtlExpired) continue;
                        address[i] = reply.Address.ToString();
                        times[i] = times[i] == null ? ms : Math.Min(times[i].Value, ms);
                        final[i] = reply.Status == IPStatus.Success;
                    }
                }
                catch (PingException) { }
            }
        }, System.Threading.Tasks.TaskCreationOptions.LongRunning)).ToArray();
        System.Threading.Tasks.Task.WaitAll(tasks);

        int end = Array.IndexOf(final, true);
        bool reached = end >= 0;
        if (!reached) end = Array.FindLastIndex(address, a => a != null);
        return new
        {
            hora = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds,
            destino = target.ToString(), llega = reached,
            saltos = Enumerable.Range(0, end + 1).Select(i => new { n = i + 1, ip = address[i], ms = times[i] == null ? (double?)null : Math.Round(times[i].Value) }).ToArray()
        };
    }

    // ---------- DNS ----------

    public static IPAddress[] DnsServers()
    {
        var nic = ActiveNic();
        return nic == null ? new IPAddress[0] : nic.GetIPProperties().DnsAddresses.Where(d => !d.IsIPv6SiteLocal).Take(3).ToArray();
    }

    // Pregunta directamente a los servidores, porque Windows contesta de memoria lo que ya conoce.
    // Basta con que uno resuelva; el segundo nombre evita culpar al DNS si falla un solo dominio.
    public static bool Resolves(IPAddress[] servers)
    {
        return new[] { "www.google.com", "www.microsoft.com" }.Any(name =>
        {
            var tasks = servers.Select(s => System.Threading.Tasks.Task.Run(() => DnsQuery(s, name, 1500) != null)).ToArray();
            System.Threading.Tasks.Task.WaitAll(tasks);
            return tasks.Any(t => t.Result);
        });
    }

    public static object DnsCheck(IEnumerable<string> servers)
    {
        var mine = servers.Distinct().Take(4).Select(s => DnsTest(s, false)).ToArray();
        var reference = new[] { DnsTest("1.1.1.1", true), DnsTest("8.8.8.8", true) };
        bool resolves;
        try { resolves = Dns.GetHostAddresses("www.microsoft.com").Length > 0; }
        catch (SocketException) { resolves = false; }
        return new { resolves = resolves, servers = mine, reference = reference };
    }

    static object DnsTest(string server, bool isReference)
    {
        IPAddress ip;
        if (!IPAddress.TryParse(server, out ip)) return new { server = server, ms = (double?)null };
        var times = new List<double>();
        for (int i = 0; i < 3; i++)
        {
            double? ms = DnsQuery(ip, "www.google.com", 1500);
            if (ms != null) times.Add(ms.Value);
            else if (i == 1 && times.Count == 0) break;
        }
        times.Sort();
        return new { server = server, ms = times.Count > 0 ? (double?)Math.Round(times[times.Count / 2], 1) : null };
    }

    static double? DnsQuery(IPAddress server, string name, int timeout)
    {
        var id = Guid.NewGuid().ToByteArray();
        var packet = new List<byte> { id[0], id[1], 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            packet.Add((byte)label.Length);
            packet.AddRange(Encoding.ASCII.GetBytes(label));
        }
        packet.AddRange(new byte[] { 0, 0, 1, 0, 1 });
        try
        {
            using (var s = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
            {
                s.ReceiveTimeout = timeout;
                s.Connect(server, 53);
                var buffer = new byte[1500];
                var watch = Stopwatch.StartNew();
                s.Send(packet.ToArray());
                int n = s.Receive(buffer);
                double ms = watch.Elapsed.TotalMilliseconds;
                // Los 4 bits bajos del cuarto byte son el código de error de DNS.
                return n >= 12 && buffer[0] == id[0] && buffer[1] == id[1] && (buffer[3] & 15) == 0 ? (double?)ms : null;
            }
        }
        catch (SocketException) { return null; }
    }

    // ---------- Web ----------

    // Página que siempre contesta 204. Otra respuesta indica un portal de acceso (hoteles, cafeterías...).
    public static object WebCheck()
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var r = (HttpWebRequest)WebRequest.Create("http://www.gstatic.com/generate_204");
            r.Timeout = 5000;
            r.AllowAutoRedirect = false;
            r.KeepAlive = false;
            using (var response = (HttpWebResponse)r.GetResponse())
                return new { ok = (int)response.StatusCode == 204, portal = (int)response.StatusCode != 204, ms = watch.ElapsedMilliseconds };
        }
        catch (WebException) { return new { ok = false, portal = false, ms = watch.ElapsedMilliseconds }; }
    }
}

class UserError : Exception
{
    public UserError(string message) : base(message) { }
}
