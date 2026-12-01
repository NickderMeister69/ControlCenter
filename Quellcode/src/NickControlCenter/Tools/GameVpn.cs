using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NickControlCenter;

/// <summary>
/// Mit Freunden zocken über Tailscale: alle sind in einem gemeinsamen, verschlüsselten Netz – als säßet ihr im selben LAN.
/// Nötig für Spiele mit LAN-Modus oder selbst gehosteten Servern ohne Portfreigabe. Für Steam-Spiele mit „Freund beitreten“
/// oder offiziellen Servern braucht man es nicht.
/// </summary>
public static class GameVpn
{
    public sealed record Peer(string Name, string Ip, bool Online, string Os, string LastSeen, bool Self)
    {
        public string Line => $"{(Online ? "🟢" : "⚪")}  {Name}   {Ip}" + (Self ? "   (du)" : Online ? "" : $"   zuletzt {LastSeen}");
    }

    public sealed record State(bool Installed, string Backend, string? AuthUrl, string? Tailnet, List<Peer> Peers)
    {
        public bool Connected => Backend == "Running";
        public bool NeedsLogin => Backend is "NeedsLogin" or "NeedsMachineAuth" || AuthUrl != null;
        public Peer? Me => Peers.FirstOrDefault(p => p.Self);
    }

    public static string? Exe()
    {
        foreach (var p in new[] { @"%ProgramFiles%\Tailscale\tailscale.exe", @"%ProgramFiles(x86)%\Tailscale\tailscale.exe", @"%LOCALAPPDATA%\Tailscale\tailscale.exe" })
        {
            var f = Environment.ExpandEnvironmentVariables(p);
            if (File.Exists(f)) return f;
        }
        return null;
    }

    private static (int Code, string Out, string Err) Cli(string args, int timeoutMs = 15000)
    {
        var exe = Exe();
        if (exe == null) return (-1, "", "Tailscale ist nicht installiert");
        try
        {
            var psi = new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, o.IsCompleted ? o.Result : "", "Zeitüberschreitung"); }
            return (p.ExitCode, o.Result, e.Result);
        }
        catch (Exception ex) { return (-1, "", ex.Message); }
    }

    public static State Read()
    {
        if (Exe() == null) return new State(false, "NotInstalled", null, null, new());
        var (code, json, err) = Cli("status --json", 8000);
        var peers = new List<Peer>();
        string backend = "Unbekannt"; string? auth = null, tailnet = null;
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            backend = r.TryGetProperty("BackendState", out var b) ? b.GetString() ?? "" : "";
            if (r.TryGetProperty("AuthURL", out var a) && a.GetString() is { Length: > 0 } au) auth = au;
            if (r.TryGetProperty("CurrentTailnet", out var tn) && tn.ValueKind == JsonValueKind.Object && tn.TryGetProperty("Name", out var tnn)) tailnet = tnn.GetString();
            if (r.TryGetProperty("Self", out var self) && self.ValueKind == JsonValueKind.Object) peers.Add(ToPeer(self, true));
            if (r.TryGetProperty("Peer", out var pm) && pm.ValueKind == JsonValueKind.Object)
                foreach (var pp in pm.EnumerateObject()) peers.Add(ToPeer(pp.Value, false));
        }
        catch { if (code != 0) backend = err.Contains("not running", StringComparison.OrdinalIgnoreCase) || err.Contains("failed to connect", StringComparison.OrdinalIgnoreCase) ? "Stopped" : "Unbekannt"; }
        var ordered = peers.OrderByDescending(p => p.Self).ThenByDescending(p => p.Online).ThenBy(p => p.Name).ToList();
        return new State(true, backend, auth, tailnet, ordered);
    }

    private static Peer ToPeer(JsonElement e, bool self)
    {
        string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var ip = e.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array
            ? ips.EnumerateArray().Select(x => x.GetString() ?? "").FirstOrDefault(x => x.Contains('.')) ?? "" : "";
        var online = self || (e.TryGetProperty("Online", out var on) && on.ValueKind == JsonValueKind.True);
        var name = S("HostName");
        var dns = S("DNSName");
        if (dns.Length > 0) name = dns.Split('.')[0];
        string last = "";
        if (DateTime.TryParse(S("LastSeen"), out var ls) && ls.Year > 2000)
        {
            var ago = DateTime.UtcNow - ls.ToUniversalTime();
            last = ago.TotalHours < 1 ? $"vor {Math.Max(1, (int)ago.TotalMinutes)} Min" : ago.TotalDays < 1 ? $"vor {(int)ago.TotalHours} Std" : $"vor {(int)ago.TotalDays} Tagen";
        }
        return new Peer(name, ip, online, S("OS"), last, self);
    }

    public static (bool Ok, string Msg) Up()
    {
        var (c, o, e) = Cli("up --timeout=20s", 30000);
        var url = Regex.Match(o + e, @"https://login\.tailscale\.com/\S+").Value;
        if (url.Length > 0) { Env.Open(url); return (false, "Bitte im Browser anmelden (z. B. mit Google) – danach verbindet es sich von selbst."); }
        return c == 0 ? (true, "Verbunden") : (false, (e + o).Trim());
    }

    public static (bool Ok, string Msg) Down()
    {
        var (c, o, e) = Cli("down");
        return c == 0 ? (true, "Getrennt") : (false, (e + o).Trim());
    }

    /// <summary>Anmelden / Konto wechseln – öffnet die Login-Seite im Browser.</summary>
    public static string Login()
    {
        var (_, o, e) = Cli("login --timeout=20s", 30000);
        var url = Regex.Match(o + e, @"https://login\.tailscale\.com/\S+").Value;
        if (url.Length > 0) { Env.Open(url); return "Login-Seite im Browser geöffnet."; }
        return "Angemeldet.";
    }

    public static string Ping(string ip)
    {
        var (c, o, e) = Cli($"ping --c 1 --timeout 5s {ip}", 10000);
        var m = Regex.Match(o, @"in (\d+)ms");
        if (c == 0 && m.Success) return $"{m.Groups[1].Value} ms" + (o.Contains("via DERP") ? " (über Relais – direkte Verbindung klappt noch nicht)" : " (direkt)");
        return "nicht erreichbar";
    }

    public static async Task<bool> InstallAsync()
    {
        await Task.Run(() => Env.Run("cmd.exe", "/d /c winget install --id Tailscale.Tailscale --exact --silent --accept-source-agreements --accept-package-agreements --disable-interactivity", 10 * 60_000));
        return Exe() != null;
    }

    /// <summary>Einladen: Freunde ins eigene Tailnet holen (Tailscale-Verwaltung, Benutzer einladen).</summary>
    public static void OpenInvite() => Env.Open("https://login.tailscale.com/admin/users");
    public static void OpenDownload() => Env.Open("https://tailscale.com/download/windows");
}
