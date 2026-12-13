// CS2 launch options: catalog of options (what works in Source 2, what is dead CS:GO folklore) and writing them into
// Steam's per-account localconfig.vdf (Steam must be closed, otherwise it overwrites the file on exit).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Win32;

class LaunchOption
{
    public string Token, Title, Desc;
    public bool On;          // selected by default
    public bool Recommended;
}

static class SteamLaunch
{
    public const string AppId = "730";

    public static readonly LaunchOption[] Options =
    {
        new LaunchOption { Token = "-console", On = true, Recommended = true, Title = "Консоль при запуске", Desc = "Консоль открыта сразу — удобно вводить команды и видеть ошибки конфига." },
        new LaunchOption { Token = "+exec autoexec", On = true, Recommended = true, Title = "Загружать autoexec.cfg", Desc = "Команды из файла ниже применяются при каждом запуске, даже если игра их сбросила." },
        new LaunchOption { Token = "-fullscreen", Title = "Сразу полноэкранный режим", Desc = "Самая низкая задержка вывода. Оверлей мониторинга в нём не виден." },
        new LaunchOption { Token = "-vulkan", Title = "Vulkan вместо DirectX 11", Desc = "На части ПК (особенно слабых и с AMD) кадры ровнее, на других хуже. Включи и сравни 1% low в мониторинге." },
        new LaunchOption { Token = "-novid", Title = "Без заставки", Desc = "Пропуск вступительного видео. Вреда нет, эффект в CS2 минимальный." },
        new LaunchOption { Token = "-high", Title = "Высокий приоритет процесса", Desc = "Не нужен с профилем «Шутеры» — он уже даёт CS2 высокий приоритет через Windows." },
        new LaunchOption { Token = "-allow_third_party_software", Title = "Разрешить сторонние программы", Desc = "Нужно для захвата игры в OBS и некоторых оверлеев (режим Trusted Mode Valve). Может немного снизить Trust Factor." },
        new LaunchOption { Token = "-sw", Title = "Оконный режим", Desc = "Запуск в окне. Вместе с -fullscreen не включай." },
        new LaunchOption { Token = "-joy", Title = "Геймпад / джойстик", Desc = "Включает ввод с геймпада, по умолчанию в CS2 он выключен." },
    };

    /// CS:GO-era options that do nothing in CS2 (or are harmful) — removed when options are applied automatically.
    public static readonly string[] Dead =
    {
        "-tickrate", "-threads", "-d3d9ex", "-dxlevel", "-nojoy", "-softparticlesdefaultoff", "-forcenovsync", "-limitvsconst", "-insecure",
        "-noforcemaccel", "-noforcemparms", "-noforcemspd", "-mainthreadpriority", "-noreflex", "-noaafonts", "-nod3d9ex", "-nohltv",
        "+cl_forcepreload", "+mat_queue_mode", "+r_dynamic", "+mat_disable_fancy_blending", "+cl_cmdrate", "+cl_updaterate", "+cl_interp",
        "+cl_interp_ratio", "+mat_picmip", "+r_drawparticles", "+rate", "+cl_showfps"
    };

    // ------------------------------------------------------------------ option strings
    /// Splits "-a +b 1 -c" into options with their arguments: ["-a", "+b 1", "-c"].
    public static List<string> Split(string s)
    {
        var res = new List<string>();
        foreach (var t in (s ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (res.Count == 0 || t.StartsWith("-") || t.StartsWith("+")) res.Add(t);
            else res[res.Count - 1] += " " + t;
        }
        return res;
    }

    static string Head(string opt) { int i = opt.IndexOf(' '); return (i < 0 ? opt : opt.Substring(0, i)).ToLowerInvariant(); }

    /// User's current options minus everything we manage or consider dead, plus the selected ones.
    public static string Merge(string current, IEnumerable<string> selected)
    {
        var managed = new HashSet<string>(Options.Select(o => Head(o.Token)).Where(h => h != "+exec").Concat(Dead), StringComparer.OrdinalIgnoreCase);
        var keep = Split(current).Where(o => !managed.Contains(Head(o)) && !(Head(o) == "+exec" && (o.ToLowerInvariant() == "+exec autoexec" || o.ToLowerInvariant() == "+exec autoexec.cfg")));
        return string.Join(" ", keep.Concat(selected));
    }

    public static List<string> DeadIn(string current)
    {
        var dead = new HashSet<string>(Dead, StringComparer.OrdinalIgnoreCase);
        return Split(current).Where(o => dead.Contains(Head(o))).ToList();
    }

    // ------------------------------------------------------------------ Steam
    public static string SteamDir()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                var p = k == null ? null : k.GetValue("SteamPath") as string;
                return p != null && Directory.Exists(p) ? p.Replace('/', '\\') : null;
            }
        }
        catch { return null; }
    }

    static string SteamExe()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                var p = k == null ? null : k.GetValue("SteamExe") as string;
                if (p != null && File.Exists(p)) return p.Replace('/', '\\');
            }
        }
        catch { }
        var d = SteamDir();
        return d != null && File.Exists(Path.Combine(d, "steam.exe")) ? Path.Combine(d, "steam.exe") : null;
    }

    /// localconfig.vdf of every Steam account on this PC, most recently used first.
    public static List<string> Configs()
    {
        var l = new List<string>();
        var d = SteamDir();
        if (d == null) return l;
        var ud = Path.Combine(d, "userdata");
        if (!Directory.Exists(ud)) return l;
        foreach (var u in Directory.GetDirectories(ud))
        {
            long id;
            if (!long.TryParse(Path.GetFileName(u), out id) || id == 0) continue;
            var f = Path.Combine(u, @"config\localconfig.vdf");
            if (File.Exists(f)) l.Add(f);
        }
        return l.OrderByDescending(f => File.GetLastWriteTimeUtc(f)).ToList();
    }

    public static bool SteamRunning() { return Process.GetProcessesByName("steam").Length > 0; }
    public static bool GameRunning() { return Process.GetProcessesByName("cs2").Length > 0; }

    /// Current CS2 launch options of the most recently used account ("" if none, null if Steam is not found).
    public static string Current()
    {
        var c = Configs();
        if (c.Count == 0) return null;
        try
        {
            var app = AppNode(Vdf.Parse(File.ReadAllText(c[0])), false);
            var lo = app == null ? null : app.Child("LaunchOptions");
            return lo == null || lo.Value == null ? "" : Vdf.Unescape(lo.Value);
        }
        catch { return null; }
    }

    static VNode AppNode(VNode root, bool create)
    {
        var n = root.Child("UserLocalConfigStore", create);
        foreach (var k in new[] { "Software", "Valve", "Steam", "apps", AppId }) { if (n == null) return null; n = n.Child(k, create); }
        return n;
    }

    /// Closes Steam (if running), writes the options into every account, starts Steam again. Returns accounts updated.
    public static int Apply(IEnumerable<string> selected, Action<string> status)
    {
        bool wasRunning = SteamRunning();
        string exe = SteamExe();
        if (wasRunning)
        {
            status("Закрываю Steam…");
            if (exe != null) try { Process.Start(exe, "-shutdown"); } catch { }
            var sw = Stopwatch.StartNew();
            while (SteamRunning() && sw.Elapsed.TotalSeconds < 45) Thread.Sleep(500);
            if (SteamRunning()) throw new InvalidOperationException("Steam не закрылся за 45 секунд — закрой его вручную (значок у часов → Выход) и нажми ещё раз");
            Thread.Sleep(1500);
        }
        int n = 0;
        var sel = selected.ToList();
        foreach (var f in Configs())
        {
            status("Записываю параметры…");
            var text = File.ReadAllText(f);
            var root = Vdf.Parse(text);
            var app = AppNode(root, true);
            var lo = app.Child("LaunchOptions", true);
            string merged = Merge(lo.Value == null ? "" : Vdf.Unescape(lo.Value), sel);
            lo.Value = Vdf.Escape(merged);
            lo.Children = null;
            var bak = f + ".uo-bak";
            File.Copy(f, File.Exists(bak) ? f + ".uo-bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") : bak, false);
            File.WriteAllText(f, Vdf.Write(root), new UTF8Encoding(false));
            n++;
        }
        if (wasRunning && exe != null) { status("Запускаю Steam…"); try { Process.Start(exe); } catch { } }
        return n;
    }

    /// Manual path: Steam's properties window of CS2.
    public static void OpenProperties()
    {
        Process.Start(new ProcessStartInfo("steam://gameproperties/" + AppId) { UseShellExecute = true });
    }
}

/// Minimal Valve KeyValues (text VDF) tree that keeps strings in their escaped form, so unknown data is written back unchanged.
class VNode
{
    public string Key, Value;                 // Value != null -> leaf
    public List<VNode> Children;

    public VNode Child(string key, bool create = false)
    {
        if (Children != null)
            foreach (var c in Children) if (string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)) return c;
        if (!create) return null;
        if (Children == null) { Children = new List<VNode>(); Value = null; }
        var n = new VNode { Key = key, Children = new List<VNode>() };
        Children.Add(n);
        return n;
    }
}

static class Vdf
{
    public static VNode Parse(string s)
    {
        int i = 0;
        var root = new VNode { Key = "", Children = new List<VNode>() };
        ParseBlock(s, ref i, root, true);
        return root;
    }

    static void ParseBlock(string s, ref int i, VNode parent, bool top)
    {
        while (true)
        {
            string key = Token(s, ref i);
            if (key == null) { if (top) return; throw new FormatException("unexpected end"); }
            if (key == "}") { if (top) throw new FormatException("unexpected }"); return; }
            if (key == "{") throw new FormatException("unexpected {");
            string val = Token(s, ref i);
            if (val == null) throw new FormatException("missing value");
            var n = new VNode { Key = key };
            if (val == "{") { n.Children = new List<VNode>(); ParseBlock(s, ref i, n, false); }
            else if (val == "}") throw new FormatException("unexpected }");
            else n.Value = val;
            parent.Children.Add(n);
            // conditional like [$WIN32] after a value: not used in localconfig.vdf, refuse rather than lose it
            int j = i; while (j < s.Length && (s[j] == ' ' || s[j] == '\t')) j++;
            if (j < s.Length && s[j] == '[') throw new FormatException("conditionals are not supported");
        }
    }

    /// Next token: "{", "}", a string (escaped form, without quotes) or null at the end.
    static string Token(string s, ref int i)
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c) || c == '﻿') { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c == '{' || c == '}') { i++; return c.ToString(); }
            if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[i]).Append(s[i + 1]); i += 2; continue; }
                    sb.Append(s[i++]);
                }
                if (i >= s.Length) throw new FormatException("unterminated string");
                i++;
                return sb.ToString();
            }
            int st = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '{' && s[i] != '}' && s[i] != '"') i++;
            return s.Substring(st, i - st);
        }
        return null;
    }

    public static string Write(VNode root)
    {
        var sb = new StringBuilder();
        foreach (var c in root.Children) Write(sb, c, 0);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, VNode n, int depth)
    {
        var ind = new string('\t', depth);
        if (n.Value != null) { sb.Append(ind).Append('"').Append(n.Key).Append("\"\t\t\"").Append(n.Value).Append("\"\n"); return; }
        sb.Append(ind).Append('"').Append(n.Key).Append("\"\n").Append(ind).Append("{\n");
        if (n.Children != null) foreach (var c in n.Children) Write(sb, c, depth + 1);
        sb.Append(ind).Append("}\n");
    }

    public static string Escape(string s) { return s.Replace("\\", "\\\\").Replace("\"", "\\\""); }
    public static string Unescape(string s) { return s.Replace("\\\"", "\"").Replace("\\\\", "\\"); }
}
