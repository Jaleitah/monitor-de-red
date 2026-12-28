using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

// Icono junto al reloj: muestra el estado, avisa de los incidentes y permite salir.
class Bandeja : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "DiagnosticoRed";

    readonly NotifyIcon icon = new NotifyIcon();
    readonly Control ui = new Control();
    readonly Icon ok = Draw(Color.FromArgb(10, 172, 35)), slow = Draw(Color.FromArgb(251, 179, 21)), down = Draw(Color.FromArgb(220, 60, 61));
    readonly bool alerts;

    public Bandeja(string address, Monitor monitor, bool alerts)
    {
        this.alerts = alerts;
        ui.CreateControl();
        var handle = ui.Handle; // fuerza su creación en este hilo para poder recibir avisos de otros

        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir panel", null, (s, e) => Process.Start(address));
        var startup = new ToolStripMenuItem("Iniciar con Windows") { CheckOnClick = true, Checked = StartsWithWindows() };
        startup.Click += (s, e) => SetStartup(startup.Checked);
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Salir y dejar de vigilar", null, (s, e) => ExitThread());

        icon.ContextMenuStrip = menu;
        icon.DoubleClick += (s, e) => Process.Start(address);
        icon.BalloonTipClicked += (s, e) => Process.Start(address);
        icon.Icon = ok;
        icon.Text = "Monitor de red: vigilando";
        icon.Visible = true;
        monitor.Notify = (incident, closed) =>
        {
            // Se copian los datos: el monitor sigue modificando el incidente.
            string kind = incident.Kind, origin = incident.Origin;
            var length = incident.End - incident.Start;
            bool truncated = incident.Truncated;
            if (ui.IsHandleCreated) ui.BeginInvoke((Action)(() => Show(kind, origin, length, closed, truncated)));
        };
    }

    void Show(string kind, string origin, TimeSpan length, bool closed, bool truncated)
    {
        string name = kind == "caida" ? "Caída de internet" : kind == "latencia" ? "Latencia alta" : kind == "dns" ? "Fallo de DNS" : "Pérdida de datos";
        string who = origin == "proveedor" ? "El router responde: apunta al proveedor."
            : origin == "local" ? "El fallo parece estar en la red local (router, WiFi o cableado)."
            : origin == "equipo" ? "Este equipo se ha quedado sin red."
            : origin == "dns" ? "Hay conexión, pero el servidor DNS no responde y las páginas no abrirán."
            : "No se puede saber si es el proveedor o la red local.";
        icon.Icon = closed ? ok : kind == "caida" ? down : slow;
        icon.Text = "Monitor de red: " + (closed ? "vigilando" : name.ToLowerInvariant());
        if (!alerts || truncated) return;
        if (closed) icon.ShowBalloonTip(5000, "Conexión recuperada", name + ": duró " + Duration(length) + ".", ToolTipIcon.Info);
        else icon.ShowBalloonTip(8000, name, who, kind == "caida" ? ToolTipIcon.Error : ToolTipIcon.Warning);
    }

    static string Duration(TimeSpan t)
    {
        if (t.TotalMinutes < 1) return (int)t.TotalSeconds + " s";
        return t.TotalHours < 1 ? (int)t.TotalMinutes + " min " + t.Seconds + " s" : (int)t.TotalHours + " h " + t.Minutes + " min";
    }

    static bool StartsWithWindows()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && (key.GetValue(RunName) as string) == Command();
    }

    static string Command() { return "\"" + Application.ExecutablePath + "\" --sin-navegador"; }

    static void SetStartup(bool enabled)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            if (enabled) key.SetValue(RunName, Command()); else key.DeleteValue(RunName, false);
    }

    static Icon Draw(Color color)
    {
        using (var bitmap = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bitmap))
        using (var brush = new SolidBrush(color))
        using (var pen = new Pen(Color.White, 4) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(brush, 1, 1, 30, 30);
            g.DrawLines(pen, new[] { new Point(6, 17), new Point(11, 17), new Point(14, 9), new Point(18, 23), new Point(21, 17), new Point(26, 17) });
            return Icon.FromHandle(bitmap.GetHicon());
        }
    }

    protected override void ExitThreadCore()
    {
        icon.Visible = false;
        base.ExitThreadCore();
    }
}
