using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// Lee los datos del WiFi con la API nativa de Windows (wlanapi.dll).
// Se usa en lugar de "netsh" porque el texto de netsh cambia con el idioma.
static class Wifi
{
    [DllImport("wlanapi.dll")]
    static extern int WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
    [DllImport("wlanapi.dll")]
    static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport("wlanapi.dll")]
    static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")]
    static extern int WlanQueryInterface(IntPtr handle, ref Guid iface, int opcode, IntPtr reserved, out int size, out IntPtr data, IntPtr type);
    [DllImport("wlanapi.dll")]
    static extern int WlanGetNetworkBssList(IntPtr handle, ref Guid iface, IntPtr ssid, int bssType, bool security, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")]
    static extern int WlanScan(IntPtr handle, ref Guid iface, IntPtr ssid, IntPtr ie, IntPtr reserved);
    [DllImport("wlanapi.dll")]
    static extern void WlanFreeMemory(IntPtr memory);

    const int CurrentConnection = 7, Channel = 8, Rssi = 0x10000102;

    // Pide a Windows que busque redes otra vez; tarda unos 4 segundos en tener el resultado.
    public static void Scan()
    {
        ForEachInterface((handle, guid) => WlanScan(handle, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
    }

    // Devuelve los datos de la conexión por GUID de adaptador (en minúsculas y sin llaves).
    public static Dictionary<string, Dictionary<string, object>> Read()
    {
        var result = new Dictionary<string, Dictionary<string, object>>();
        ForEachInterface((handle, guid) =>
        {
            var info = Connection(handle, guid);
            if (info != null) result[guid.ToString("D").ToLowerInvariant()] = info;
        });
        return result;
    }

    static void ForEachInterface(Action<IntPtr, Guid> action)
    {
        IntPtr handle;
        uint version;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out version, out handle) != 0) return;
        }
        catch (DllNotFoundException) { return; }

        IntPtr list = IntPtr.Zero;
        try
        {
            if (WlanEnumInterfaces(handle, IntPtr.Zero, out list) != 0) return;
            int count = Marshal.ReadInt32(list);
            for (int i = 0; i < count; i++)
            {
                IntPtr item = IntPtr.Add(list, 8 + i * 532);
                action(handle, (Guid)Marshal.PtrToStructure(item, typeof(Guid)));
            }
        }
        finally
        {
            if (list != IntPtr.Zero) WlanFreeMemory(list);
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    static Dictionary<string, object> Connection(IntPtr handle, Guid guid)
    {
        int size;
        IntPtr data;
        if (WlanQueryInterface(handle, ref guid, CurrentConnection, IntPtr.Zero, out size, out data, IntPtr.Zero) != 0) return null;
        var info = new Dictionary<string, object>();
        byte[] bssid = new byte[6];
        try
        {
            // Desplazamientos de la estructura WLAN_CONNECTION_ATTRIBUTES.
            int length = Math.Min(32, Math.Max(0, Marshal.ReadInt32(data, 520)));
            var ssid = new byte[length];
            Marshal.Copy(IntPtr.Add(data, 524), ssid, 0, length);
            Marshal.Copy(IntPtr.Add(data, 560), bssid, 0, 6);
            info["ssid"] = Encoding.UTF8.GetString(ssid);
            info["standard"] = Standard(Marshal.ReadInt32(data, 568));
            info["signal"] = Marshal.ReadInt32(data, 576);
            info["rxMbps"] = Marshal.ReadInt32(data, 580) / 1000.0;
            info["txMbps"] = Marshal.ReadInt32(data, 584) / 1000.0;
            info["secured"] = Marshal.ReadInt32(data, 588) != 0;
        }
        finally { WlanFreeMemory(data); }

        int? channel = QueryInt(handle, guid, Channel);
        info["channel"] = channel;
        info["rssi"] = QueryInt(handle, guid, Rssi);
        string mac = Mac(bssid);
        var points = AccessPoints(handle, guid, (string)info["ssid"], mac);
        var current = points.Find(p => (bool)p["connected"]);
        info["bssid"] = mac;
        // Algunos controladores dan la señal sin signo en la consulta directa; la lista de redes es fiable.
        if (current != null) info["rssi"] = current["rssi"];
        info["band"] = current != null ? current["band"] : Band(0, channel);
        info["accessPoints"] = points;
        return info;
    }

    static int? QueryInt(IntPtr handle, Guid guid, int opcode)
    {
        int size;
        IntPtr data;
        if (WlanQueryInterface(handle, ref guid, opcode, IntPtr.Zero, out size, out data, IntPtr.Zero) != 0) return null;
        try { return Marshal.ReadInt32(data); }
        finally { WlanFreeMemory(data); }
    }

    // Todos los puntos de acceso visibles que emiten la misma red (router, repetidores...).
    static List<Dictionary<string, object>> AccessPoints(IntPtr handle, Guid guid, string ssid, string connected)
    {
        var points = new List<Dictionary<string, object>>();
        IntPtr list;
        if (WlanGetNetworkBssList(handle, ref guid, IntPtr.Zero, 3, false, IntPtr.Zero, out list) != 0) return points;
        try
        {
            int count = Marshal.ReadInt32(list, 4);
            for (int i = 0; i < count; i++)
            {
                // Desplazamientos de la estructura WLAN_BSS_ENTRY.
                IntPtr entry = IntPtr.Add(list, 8 + i * 360);
                var name = new byte[Math.Min(32, Math.Max(0, Marshal.ReadInt32(entry)))];
                Marshal.Copy(IntPtr.Add(entry, 4), name, 0, name.Length);
                if (Encoding.UTF8.GetString(name) != ssid) continue;
                var bssid = new byte[6];
                Marshal.Copy(IntPtr.Add(entry, 40), bssid, 0, 6);
                string mac = Mac(bssid);
                int phy = Marshal.ReadInt32(entry, 52);
                var p = new Dictionary<string, object>();
                p["bssid"] = mac;
                p["connected"] = mac == connected;
                p["standard"] = Standard(phy);
                p["generation"] = phy == 7 ? 4 : phy == 8 ? 5 : phy == 10 ? 6 : phy == 11 ? 7 : 0;
                p["rssi"] = Marshal.ReadInt32(entry, 56);
                p["signal"] = Marshal.ReadInt32(entry, 60);
                p["band"] = Band(Marshal.ReadInt32(entry, 92) / 1000, null);
                points.Add(p);
            }
            return points;
        }
        finally { WlanFreeMemory(list); }
    }

    static string Mac(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", ":"); }

    static string Band(int mhz, int? channel)
    {
        if (mhz >= 5925) return "6 GHz";
        if (mhz >= 4900) return "5 GHz";
        if (mhz >= 2400) return "2,4 GHz";
        // Sin frecuencia, el canal basta salvo en 6 GHz, que repite numeración.
        if (channel == null || channel <= 0) return null;
        return channel <= 14 ? "2,4 GHz" : "5 GHz";
    }

    static string Standard(int phy)
    {
        switch (phy)
        {
            case 4: return "802.11a";
            case 5: return "802.11b";
            case 6: return "802.11g";
            case 7: return "WiFi 4 (802.11n)";
            case 8: return "WiFi 5 (802.11ac)";
            case 10: return "WiFi 6 (802.11ax)";
            case 11: return "WiFi 7 (802.11be)";
            default: return null;
        }
    }
}
