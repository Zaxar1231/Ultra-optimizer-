// "Игры" page: in-game monitoring (live tiles, overlay, session charts and diagnosis) and the shooters tab (CS2 / VALORANT).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

partial class MainUi
{
    MonitorEngine monitor;
    readonly List<MonSample> monSamples = new List<MonSample>();
    readonly Dictionary<string, TextBlock[]> monTiles = new Dictionary<string, TextBlock[]>();
    GameOverlay overlay;
    bool monStarting, recording, sensorsVisible, monLoading;
    int overlayMode, overlayCorner, gameMiss;          // mode: 0 off, 1 only in games, 2 always
    const string MonKey = @"Software\UltimateOptimizer\Monitor";

    void InitGames()
    {
        var tabs = new[] { new[] { "GamesTabMon", "GamesMonPanel" }, new[] { "GamesTabShoot", "GamesShootPanel" } };
        foreach (var t in tabs)
        {
            string panel = t[1];
            E<RadioButton>(t[0]).Checked += delegate { foreach (var x in tabs) E<FrameworkElement>(x[1]).Visibility = x[1] == panel ? Visibility.Visible : Visibility.Collapsed; };
        }

        monitor = new MonitorEngine();
        monitor.Sampled += s => root.Dispatcher.BeginInvoke((Action)(() => OnMonSample(s)));
        var tiles = E<WrapPanel>("MonTiles");
        foreach (var t in new[] { new[] { "fps", "FPS" }, new[] { "cpu", "Процессор" }, new[] { "cput", "Температура CPU" },
                                  new[] { "gpu", "Видеокарта" }, new[] { "gput", "Температура GPU" }, new[] { "ram", "Память" } })
            tiles.Children.Add(MonTile(t[0], t[1]));
        ClearTiles();
        E<TextBlock>("MonSources").Text = MonitorEngine.PmReady() ? "" :
            "При первом запуске скачаем PresentMon от Intel (1 МБ, открытый код) — он считает FPS по событиям Windows, ничего не внедряя в игру. Безопасно для VAC, Vanguard и FACEIT.";
        Click("MonStart", StartRecording);
        Click("MonStop", () => StopRecording(true));
        Click("MonFolder", () => { Directory.CreateDirectory(MonitorEngine.SessionDir); OpenFolder(MonitorEngine.SessionDir); });
        Click("MonReset", () => { sensorStats.Clear(); foreach (var r in sensorRows.Values) r.Reset(); });
        Click("MonHwinfo", ConnectHwinfo);
        BuildSensorHead();

        // overlay settings (remembered)
        monLoading = true;
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(MonKey))
                if (k != null)
                {
                    overlayMode = Math.Max(0, Math.Min(2, Convert.ToInt32(k.GetValue("OverlayMode", 0))));
                    overlayCorner = Math.Max(0, Math.Min(3, Convert.ToInt32(k.GetValue("OverlayCorner", 0))));
                    E<CheckBox>("OvDetailed").IsChecked = Convert.ToInt32(k.GetValue("OverlayDetailed", 0)) == 1;
                }
        }
        catch { }
        var modes = new[] { "OvOff", "OvGames", "OvAlways" };
        var corners = new[] { "OvTL", "OvTR", "OvBL", "OvBR" };
        E<RadioButton>(modes[overlayMode]).IsChecked = true;
        E<RadioButton>(corners[overlayCorner]).IsChecked = true;
        for (int i = 0; i < modes.Length; i++) { int m = i; E<RadioButton>(modes[i]).Checked += delegate { overlayMode = m; SaveOverlay(); }; }
        for (int i = 0; i < corners.Length; i++) { int c = i; E<RadioButton>(corners[i]).Checked += delegate { overlayCorner = c; SaveOverlay(); }; }
        E<CheckBox>("OvDetailed").Checked += delegate { SaveOverlay(); };
        E<CheckBox>("OvDetailed").Unchecked += delegate { SaveOverlay(); };
        monLoading = false;

        // the sensor table and live tiles run only while visible (or while the overlay / a recording needs them)
        E<FrameworkElement>("GamesMonPanel").IsVisibleChanged += delegate
        {
            sensorsVisible = E<FrameworkElement>("GamesMonPanel").IsVisible;
            EnsureMonitor();
        };
        root.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, (Action)(() => { if (!screenshotMode) EnsureMonitor(); }));

        InitShooters();
    }

    void SaveOverlay()
    {
        if (monLoading) return;
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(MonKey))
            {
                k.SetValue("OverlayMode", overlayMode, RegistryValueKind.DWord);
                k.SetValue("OverlayCorner", overlayCorner, RegistryValueKind.DWord);
                k.SetValue("OverlayDetailed", E<CheckBox>("OvDetailed").IsChecked == true ? 1 : 0, RegistryValueKind.DWord);
            }
        }
        catch { }
        if (overlay != null) { overlay.Corner = overlayCorner; overlay.Detailed = E<CheckBox>("OvDetailed").IsChecked == true; overlay.Place(); }
        if (overlayMode == 0) ShowOverlay(false);
        EnsureMonitor();
        if (overlayMode > 0 && !screenshotMode)
            Snack(overlayMode == 1 ? "Оверлей появится, когда на переднем плане будет игра" : "Оверлей включён поверх всех окон");
    }

    /// Starts the engine when something needs it (recording, overlay, visible sensor table) and stops it otherwise.
    void EnsureMonitor()
    {
        if (screenshotMode || monitor == null) return;
        bool need = recording || overlayMode > 0 || sensorsVisible;
        if (need && !monitor.Running && !monStarting)
        {
            if (!MonitorEngine.PmReady())
            {
                monStarting = true;
                E<TextBlock>("MonSources").Text = "Скачиваю PresentMon…";
                Background<bool>(false, () => { MonitorEngine.DownloadPm(null); return true; }, (ok, ex) =>
                {
                    monStarting = false;
                    if (ex != null) Snack("PresentMon не скачался (" + ex.Message + ") — FPS не будет, остальное показываем");
                    if (recording || overlayMode > 0 || sensorsVisible) { monitor.Start(); UpdateSources(); }
                });
                return;
            }
            monitor.Start();
            UpdateSources();
        }
        else if (!need && monitor.Running)
        {
            monitor.Stop();
            ShowOverlay(false);
        }
    }

    // ------------------------------------------------------------------ live tiles
    Border MonTile(string key, string caption)
    {
        var b = new Border { Style = (Style)Res("FilledCard"), Width = 150, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(16, 14, 16, 14) };
        var sp = new StackPanel();
        var c = new TextBlock { Text = caption, FontSize = 12.5 };
        c.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
        var v = new TextBlock { FontFamily = (FontFamily)Res("DisplayFont"), FontSize = 30, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 0) };
        v.SetResourceReference(TextBlock.ForegroundProperty, "OnSurface");
        var sub = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
        sp.Children.Add(c); sp.Children.Add(v); sp.Children.Add(sub);
        b.Child = sp;
        monTiles[key] = new[] { v, sub };
        return b;
    }

    void Tile(string key, string value, string sub, bool hot)
    {
        var t = monTiles[key];
        t[0].Text = value; t[1].Text = sub;
        t[0].SetResourceReference(TextBlock.ForegroundProperty, hot ? "Error" : "OnSurface");
    }

    void ClearTiles() { foreach (var k in monTiles.Keys.ToList()) Tile(k, "—", " ", false); }

    static string N0(double v) { return double.IsNaN(v) ? "—" : Math.Round(v).ToString("0", CultureInfo.CurrentCulture); }
    static string Deg(double v) { return double.IsNaN(v) ? "—" : Math.Round(v) + " °C"; }

    void FillTiles(MonSample s)
    {
        Tile("fps", N0(s.Fps), double.IsNaN(s.Fps) ? (MonitorEngine.PmReady() ? "игра не найдена" : "нет PresentMon") : "1% low " + N0(s.Low1) + " · " + Short(s.Game), false);
        Tile("cpu", double.IsNaN(s.CpuLoad) ? "—" : N0(s.CpuLoad) + "%",
             (double.IsNaN(s.CpuClock) ? "" : s.CpuClock.ToString("0.0", CultureInfo.CurrentCulture) + " ГГц · ") + "ядро " + N0(s.CpuMaxCore) + "%", false);
        Tile("cput", Deg(s.CpuTemp), s.CpuThermal ? "троттлинг!" : double.IsNaN(s.CpuTemp) ? "нужен HWiNFO" : !double.IsNaN(s.CpuPower) ? N0(s.CpuPower) + " Вт" : monitor.TempSource == "ACPI" ? "датчик ACPI, примерно" : " ",
             s.CpuThermal || s.CpuTemp >= 95);
        Tile("gpu", double.IsNaN(s.GpuLoad) ? "—" : N0(s.GpuLoad) + "%",
             (double.IsNaN(s.GpuClock) ? "" : N0(s.GpuClock) + " МГц") + (double.IsNaN(s.GpuPower) ? "" : " · " + N0(s.GpuPower) + " Вт") + (s.GpuPowerCap ? " · лимит" : ""), false);
        Tile("gput", Deg(s.GpuTemp), s.GpuThermal ? "троттлинг!" : double.IsNaN(s.VramUsed) ? " " : "VRAM " + s.VramUsed.ToString("0.0", CultureInfo.CurrentCulture) + " ГБ", s.GpuThermal || s.GpuTemp >= 87);
        double total = Benchmark.TotalRamGb();
        Tile("ram", double.IsNaN(s.RamUsed) ? "—" : s.RamUsed.ToString("0.0", CultureInfo.CurrentCulture) + " ГБ", "из " + Math.Round(total) + " ГБ", s.RamUsed > total * 0.9);
    }

    static string Short(string game)
    {
        if (string.IsNullOrEmpty(game)) return "";
        return game.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? game.Substring(0, game.Length - 4) : game;
    }

    // ------------------------------------------------------------------ recording
    void StartRecording()
    {
        if (recording) return;
        monSamples.Clear();
        monitor.ResetRecording();
        monitor.Record = true;
        recording = true;
        E<StackPanel>("MonResult").Visibility = Visibility.Collapsed;
        E<Button>("MonStart").Visibility = Visibility.Collapsed;
        E<Button>("MonStop").Visibility = Visibility.Visible;
        E<TextBlock>("MonTitle").Text = "Идёт запись · 0:00";
        E<TextBlock>("MonText").Text = "Запусти игру и играй как обычно — окно можно свернуть. FPS считается для игры, которая сейчас на переднем плане. Чтобы видеть цифры прямо в игре, включи оверлей ниже.";
        EnsureMonitor();
    }

    void UpdateSources()
    {
        var parts = new List<string>();
        parts.Add("FPS: " + (monitor.FpsSource != "" ? monitor.FpsSource : "нет"));
        parts.Add("видеокарта: " + (monitor.GpuSource != "" ? monitor.GpuSource : "нет данных"));
        parts.Add("температуры: " + (monitor.TempSource == "HWiNFO" ? "HWiNFO" : monitor.TempSource == "ACPI" ? "датчик ACPI (примерно)" : "только GPU NVIDIA"));
        string text = "Источники — " + string.Join(", ", parts) + ".";
        if (monitor.Error != null) text += " " + monitor.Error;
        E<TextBlock>("MonSources").Text = text;
        E<TextBlock>("MonSensorHint").Text = monitor.TempSource == "HWiNFO"
            ? "Все датчики HWiNFO подключены: температуры ядер, напряжения, вентиляторы, лимиты мощности. Нажми на заголовок группы, чтобы свернуть её."
            : "Windows отдаёт загрузку, частоты, память, диски, сеть, батарею и видеокарту NVIDIA. Температуры ядер, напряжения и вентиляторы читаются только драйвером — нажми «Подключить HWiNFO», и они появятся здесь.";
        E<Button>("MonHwinfo").Visibility = monitor.TempSource == "HWiNFO" ? Visibility.Collapsed : Visibility.Visible;
    }

    void OnMonSample(MonSample s)
    {
        if (!monitor.Running) return;
        if (E<FrameworkElement>("GamesMonPanel").IsVisible) { FillTiles(s); UpdateSensors(s.Sensors); }
        UpdateOverlay(s);
        if (recording)
        {
            s.T = monSamples.Count;
            monSamples.Add(s);
            var t = TimeSpan.FromSeconds(s.T);
            E<TextBlock>("MonTitle").Text = "Идёт запись · " + (int)t.TotalMinutes + ":" + t.Seconds.ToString("00") + (string.IsNullOrEmpty(s.Game) ? "" : " · " + Short(s.Game));
        }
        if ((int)s.T % 5 == 1 || monSamples.Count == 1) UpdateSources();
    }

    void UpdateOverlay(MonSample s)
    {
        gameMiss = s.GameInFront ? 0 : Math.Min(gameMiss + 1, 100);
        bool show = overlayMode == 2 || (overlayMode == 1 && gameMiss < 3);   // "only in games": hide 3 s after the game leaves the foreground
        if (!show) { if (overlay != null && overlay.IsVisible) overlay.Hide(); return; }
        ShowOverlay(true);
        if (overlay == null) return;
        if (!overlay.IsVisible) overlay.Show();
        overlay.Update(s);
    }

    void StopRecording(bool show)
    {
        if (!recording) return;
        recording = false;
        monitor.Record = false;
        E<Button>("MonStart").Visibility = Visibility.Visible;
        E<Button>("MonStop").Visibility = Visibility.Collapsed;
        E<TextBlock>("MonTitle").Text = "Запусти запись и играй";
        E<TextBlock>("MonText").Text = "Каждую секунду пишем FPS, загрузку и частоты процессора и видеокарты, температуры. После игры покажем графики и объясним, отчего были просадки.";
        var frames = monitor.RecordedFrames();
        EnsureMonitor();
        if (!show) return;
        string file = null;
        try { if (monSamples.Count > 0) file = MonitorEngine.SaveCsv(monSamples); } catch { }
        ShowMonResult(monSamples, frames, file);
    }

    /// Called when the window closes.
    void ShutdownMonitor()
    {
        try
        {
            recording = false; overlayMode = 0; sensorsVisible = false;
            ShowOverlay(false);
            if (monitor != null && monitor.Running) monitor.Stop();
        }
        catch { }
    }

    void ShowOverlay(bool on)
    {
        if (on && overlay == null && !screenshotMode)
        {
            overlay = new GameOverlay { Corner = overlayCorner, Detailed = E<CheckBox>("OvDetailed").IsChecked == true };
            overlay.Show();
        }
        else if (!on && overlay != null) { overlay.Close(); overlay = null; }
    }

    // ------------------------------------------------------------------ HWiNFO-like sensor table
    class SensorRow
    {
        public TextBlock Cur, Min, Max, Avg;
        public string Unit;
        double min = double.NaN, max = double.NaN, sum; int n;
        public void Reset() { min = max = double.NaN; sum = 0; n = 0; Min.Text = Max.Text = Avg.Text = ""; }
        public void Set(double v)
        {
            Cur.Text = Fmt(v, Unit);
            if (double.IsNaN(v) || double.IsInfinity(v)) return;
            if (!(v >= min)) min = v;
            if (!(v <= max)) max = v;
            sum += v; n++;
            Min.Text = Fmt(min, Unit); Max.Text = Fmt(max, Unit);
            Avg.Text = Unit == "да/нет" || Unit == "Yes/No" ? Math.Round(sum / n * 100) + "% времени" : Fmt(sum / n, Unit);
        }
    }

    readonly Dictionary<string, SensorRow> sensorRows = new Dictionary<string, SensorRow>();
    readonly Dictionary<string, StackPanel> sensorGroups = new Dictionary<string, StackPanel>();
    readonly HashSet<string> sensorStats = new HashSet<string>();
    readonly HashSet<string> collapsedGroups = new HashSet<string>();

    static string Fmt(double v, string unit)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) return "—";
        if (unit == "да/нет" || unit == "Yes/No") return v > 0 ? "да" : "нет";
        double a = Math.Abs(v);
        string f = unit == "ГГц" || unit == "В" || unit == "V" ? "0.00" : unit == "°C" || unit == "%" || unit == "МГц" || unit == "MHz" || unit == "RPM" || unit == "" ? "0" : a >= 100 ? "0" : a >= 10 ? "0.0" : "0.00";
        return v.ToString(f, CultureInfo.CurrentCulture) + (unit == "" ? "" : " " + unit);
    }

    static Grid SensorGrid()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        return g;
    }

    TextBlock Cell(Grid g, int col, string text, string brush, bool bold)
    {
        var t = new TextBlock { Text = text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                                TextAlignment = col == 0 ? TextAlignment.Left : TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (col > 0) t.FontFamily = (FontFamily)Res("MonoFont");
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        Grid.SetColumn(t, col);
        g.Children.Add(t);
        return t;
    }

    void BuildSensorHead()
    {
        var head = E<Grid>("MonSensorHead");
        var g = SensorGrid();
        string[] names = { "Датчик", "Текущее", "Мин.", "Макс.", "Среднее" };
        for (int i = 0; i < 5; i++) Cell(g, i, names[i], "OnSurfaceVariant", true).FontFamily = (FontFamily)Res("TextFont");
        head.Children.Add(g);
    }

    void UpdateSensors(List<SensorValue> list)
    {
        if (list == null) return;
        var host = E<StackPanel>("MonSensors");
        foreach (var v in list)
        {
            StackPanel body;
            if (!sensorGroups.TryGetValue(v.Group, out body))
            {
                string group = v.Group;
                var head = new Border { Padding = new Thickness(20, 10, 16, 8), Cursor = System.Windows.Input.Cursors.Hand };
                head.SetResourceReference(Border.BackgroundProperty, "SurfaceContainer");
                var hp = new DockPanel();
                var arrow = new TextBlock { Text = "", FontFamily = iconFont, FontSize = 11, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
                arrow.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
                var title = new TextBlock { Text = group, FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
                title.SetResourceReference(TextBlock.ForegroundProperty, "Primary");
                hp.Children.Add(arrow); hp.Children.Add(title);
                head.Child = hp;
                body = new StackPanel { Margin = new Thickness(20, 2, 16, 6) };
                var b = body;
                if (collapsedGroups.Contains(group)) { b.Visibility = Visibility.Collapsed; arrow.Text = ""; }
                head.MouseLeftButtonUp += delegate
                {
                    bool hide = b.Visibility == Visibility.Visible;
                    b.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
                    arrow.Text = hide ? "" : "";
                    if (hide) collapsedGroups.Add(group); else collapsedGroups.Remove(group);
                };
                host.Children.Add(head);
                host.Children.Add(body);
                sensorGroups[group] = body;
            }
            string key = v.Group + "|" + v.Name;
            SensorRow row;
            if (!sensorRows.TryGetValue(key, out row))
            {
                var g = SensorGrid();
                g.Margin = new Thickness(21, 3, 0, 3);
                Cell(g, 0, v.Name, "OnSurface", false);
                row = new SensorRow { Unit = v.Unit, Cur = Cell(g, 1, "", "OnSurface", true), Min = Cell(g, 2, "", "OnSurfaceVariant", false),
                                      Max = Cell(g, 3, "", "OnSurfaceVariant", false), Avg = Cell(g, 4, "", "OnSurfaceVariant", false) };
                body.Children.Add(g);
                sensorRows[key] = row;
            }
            row.Set(v.Value);
        }
    }

    /// HWiNFO: start it with Shared Memory on (installs through winget if missing). Its sensors then appear in the table.
    void ConnectHwinfo()
    {
        string exe = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Select(d => Path.Combine(d, @"HWiNFO64\HWiNFO64.exe")).FirstOrDefault(File.Exists);
        if (exe == null)
        {
            Dialog("", "Установить HWiNFO?",
                "HWiNFO — бесплатная программа, которая читает все датчики: температуры ядер, напряжения, вентиляторы. Поставим её через winget (официальный пакет REALiX.HWiNFO), включим общий доступ к датчикам и запустим свёрнутой.",
                "Установить", () =>
                {
                    Snack("Устанавливаю HWiNFO через winget…");
                    Background<string>(false, () =>
                    {
                        var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("winget",
                            "install -e --id REALiX.HWiNFO --silent --accept-package-agreements --accept-source-agreements") { UseShellExecute = false, CreateNoWindow = true });
                        if (p != null) p.WaitForExit(300000);
                        return new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
                            .Select(d => Path.Combine(d, @"HWiNFO64\HWiNFO64.exe")).FirstOrDefault(File.Exists);
                    }, (path, ex) =>
                    {
                        if (path == null) { Snack("Не получилось поставить через winget — скачай HWiNFO с hwinfo.com", "Открыть", () => Program.Open("https://www.hwinfo.com/download/")); return; }
                        StartHwinfo(path);
                    });
                }, false);
            return;
        }
        StartHwinfo(exe);
    }

    void StartHwinfo(string exe)
    {
        try
        {
            // HWiNFO64.INI next to the exe: sensors-only mode, shared memory on, start minimized
            string ini = Path.ChangeExtension(exe, ".INI");
            var lines = File.Exists(ini) ? File.ReadAllLines(ini).ToList() : new List<string> { "[Settings]" };
            int sec = lines.FindIndex(l => l.Trim().Equals("[Settings]", StringComparison.OrdinalIgnoreCase));
            if (sec < 0) { lines.Insert(0, "[Settings]"); sec = 0; }
            foreach (var kv in new[] { "SensorsOnly=1", "SensorsSM=1", "MinimalizeSensors=1", "MinimalizeMainWnd=1", "ShowWelcomeAndProgress=0" })
            {
                string name = kv.Substring(0, kv.IndexOf('=') + 1);
                int i = lines.FindIndex(sec, l => l.StartsWith(name, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) lines[i] = kv; else lines.Insert(sec + 1, kv);
            }
            File.WriteAllLines(ini, lines);
            if (System.Diagnostics.Process.GetProcessesByName("HWiNFO64").Length > 0)
                Snack("HWiNFO уже запущен: включи в его настройках «Shared Memory Support» или перезапусти его — настройка уже записана");
            else
            {
                System.Diagnostics.Process.Start(exe);
                Snack("HWiNFO запущен свёрнутым — датчики появятся в таблице через несколько секунд");
            }
        }
        catch (Exception e) { Snack("Не удалось запустить HWiNFO: " + e.Message); }
    }

    // ------------------------------------------------------------------ results
    static double Pct(float[] sorted, double p) { return sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * p))]; }

    static double Avg(IEnumerable<MonSample> l, Func<MonSample, double> f)
    {
        var v = l.Select(f).Where(x => !double.IsNaN(x)).ToList();
        return v.Count > 0 ? v.Average() : double.NaN;
    }

    static double Max(IEnumerable<MonSample> l, Func<MonSample, double> f)
    {
        var v = l.Select(f).Where(x => !double.IsNaN(x)).ToList();
        return v.Count > 0 ? v.Max() : double.NaN;
    }

    void ShowMonResult(List<MonSample> samples, float[] frames, string file)
    {
        E<StackPanel>("MonResult").Visibility = Visibility.Visible;
        var sorted = (float[])frames.Clone();
        Array.Sort(sorted);
        double avgFps = sorted.Length > 0 ? 1000.0 / sorted.Average(x => (double)x) : double.NaN;
        double low1 = 1000.0 / Pct(sorted, 0.99), low01 = 1000.0 / Pct(sorted, 0.999);
        var game = samples.Where(s => !string.IsNullOrEmpty(s.Game)).GroupBy(s => s.Game).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        var t = TimeSpan.FromSeconds(samples.Count);
        E<TextBlock>("MonResultTitle").Text = "Итоги сессии · " + (int)t.TotalMinutes + " мин " + t.Seconds + " с" + (game != null ? " · " + Short(game) : "");

        var sum = E<WrapPanel>("MonSummary");
        sum.Children.Clear();
        Action<string, string, string> stat = (cap, val, hint) =>
        {
            var b = new Border { Style = (Style)Res("OutlinedCard"), Width = 150, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(16, 12, 16, 12), ToolTip = hint };
            var sp = new StackPanel();
            var c = new TextBlock { Text = cap, FontSize = 12.5 }; c.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
            var v = new TextBlock { Text = val, FontFamily = (FontFamily)Res("DisplayFont"), FontSize = 24, FontWeight = FontWeights.SemiBold }; v.SetResourceReference(TextBlock.ForegroundProperty, "OnSurface");
            sp.Children.Add(c); sp.Children.Add(v); b.Child = sp;
            sum.Children.Add(b);
        };
        stat("Средний FPS", N0(avgFps), "Среднее по всем кадрам игры");
        stat("1% low", N0(low1), "FPS худшего 1% кадров — насколько ощутимы просадки");
        stat("0.1% low", N0(low01), "FPS худших 0.1% кадров — одиночные фризы");
        stat("Макс. CPU", Deg(Max(samples, s => s.CpuTemp)), "Максимальная температура процессора");
        stat("Макс. GPU", Deg(Max(samples, s => s.GpuTemp)), "Максимальная температура видеокарты");
        stat("CPU / GPU", N0(Avg(samples, s => s.CpuLoad)) + " / " + N0(Avg(samples, s => s.GpuLoad)) + "%", "Средняя загрузка за сессию");

        var diag = E<StackPanel>("MonDiag");
        diag.Children.Clear();
        foreach (var d in Diagnose(samples, sorted, avgFps, low1)) diag.Children.Add(InfoRow(d[0], d[1], d[2], d[3]));
        if (file != null)
            diag.Children.Add(InfoRow("\uE8A5", "Запись сохранена", file + " — открывается в Excel (разделитель «;»).", null));
        FixFirstDivider(diag);

        var charts = E<StackPanel>("MonCharts");
        charts.Children.Clear();
        charts.Children.Add(Chart("FPS", new[] { "FPS" }, new[] { "Primary" }, new[] { samples.Select(s => s.Fps).ToArray() }, 0, double.NaN, ""));
        charts.Children.Add(Chart("Загрузка", new[] { "CPU", "самое загруженное ядро", "GPU" }, new[] { "Primary", "OutlineVariant", "Tertiary" },
            new[] { samples.Select(s => s.CpuLoad).ToArray(), samples.Select(s => s.CpuMaxCore).ToArray(), samples.Select(s => s.GpuLoad).ToArray() }, 0, 100, "%"));
        charts.Children.Add(Chart("Температуры", new[] { "CPU", "GPU" }, new[] { "Primary", "Tertiary" },
            new[] { samples.Select(s => s.CpuTemp).ToArray(), samples.Select(s => s.GpuTemp).ToArray() }, 30, double.NaN, " °C"));
        charts.Children.Add(Chart("Частоты", new[] { "CPU, МГц", "GPU, МГц" }, new[] { "Primary", "Tertiary" },
            new[] { samples.Select(s => s.CpuClock * 1000).ToArray(), samples.Select(s => s.GpuClock).ToArray() }, 0, double.NaN, ""));
    }

    /// {glyph, title, text, severity: "bad" | "ok" | null}
    List<string[]> Diagnose(List<MonSample> samples, float[] sortedFrames, double avgFps, double low1)
    {
        var r = new List<string[]>();
        var withFps = samples.Where(s => !double.IsNaN(s.Fps)).ToList();
        if (withFps.Count < 5)
        {
            r.Add(new[] { "\uE7BA", "Игра не попала в запись",
                MonitorEngine.PmReady() ? "За сессию почти не было кадров от игр. Запусти запись, затем игру, и сыграй хотя бы минуту. Если игра шла, а FPS пустой — перезапусти программу от имени администратора."
                                        : "PresentMon не скачался, поэтому FPS не считался. Проверь интернет и запусти запись снова.", "bad" });
        }
        double median = withFps.Count > 0 ? withFps.Select(s => s.Fps).OrderBy(x => x).ElementAt(withFps.Count / 2) : double.NaN;
        var low = withFps.Where(s => s.Fps < median * 0.7).ToList();

        double cpuT = Max(samples, s => s.CpuTemp), gpuT = Max(samples, s => s.GpuTemp);
        int cpuThr = samples.Count(s => s.CpuThermal), gpuThr = samples.Count(s => s.GpuThermal);
        if (cpuThr > 0 || cpuT >= 95)
            r.Add(new[] { "\uE9CA", "Процессор перегревается" + (double.IsNaN(cpuT) ? "" : " — до " + Math.Round(cpuT) + " °C"),
                "Он сбрасывает частоту, чтобы не сгореть (" + (cpuThr > 0 ? "троттлинг " + cpuThr + " с" : "95 °C и выше — предел") + "). Это главная причина просадок на ноутбуках: почисти систему охлаждения, поставь подставку, в утилите производителя выбери режим «Производительность», попробуй андервольт (ThrottleStop / утилита производителя).", "bad" });
        else if (!double.IsNaN(cpuT))
            r.Add(new[] { "\uE9CA", "Температура процессора в норме — до " + Math.Round(cpuT) + " °C", "Перегрева нет, частота не сбрасывалась из-за температуры.", "ok" });
        if (gpuThr > 0 || gpuT >= 87)
            r.Add(new[] { "\uE9CA", "Видеокарта перегревается" + (double.IsNaN(gpuT) ? "" : " — до " + Math.Round(gpuT) + " °C"),
                "Видеокарта снижает частоту из-за температуры" + (gpuThr > 0 ? " (" + gpuThr + " с)" : "") + ". Почисти охлаждение, подними обороты вентиляторов или ограничь FPS — она будет меньше греться.", "bad" });
        else if (!double.IsNaN(gpuT))
            r.Add(new[] { "\uE9CA", "Температура видеокарты в норме — до " + Math.Round(gpuT) + " °C", "Перегрева видеокарты нет.", "ok" });

        // game on the integrated GPU: NVIDIA idles while the game renders
        var nvIdle = withFps.Where(s => !double.IsNaN(s.GpuClock) && !double.IsNaN(s.GpuLoad)).ToList();
        if (monitor.GpuSource == "nvidia-smi" && nvIdle.Count >= 10 && nvIdle.Average(s => s.GpuLoad) < 12 && avgFps < 400)
            r.Add(new[] { "\uE7F4", "Похоже, игра идёт на встроенной видеокарте",
                "Видеокарта NVIDIA почти не загружена (" + N0(nvIdle.Average(s => s.GpuLoad)) + "%), хотя игра работает. Включи твик «CS2 и VALORANT: дискретная видеокарта» (профиль «Шутеры») или Параметры → Дисплей → Графика → выбери игру → «Высокая производительность». Если в ноутбуке есть MUX-переключатель (режим «Только дискретная графика» в утилите производителя) — включи его.", "bad" });

        if (low.Count >= 3)
        {
            double gpu = Avg(low, s => s.GpuLoad), core = Avg(low, s => s.CpuMaxCore), cpu = Avg(low, s => s.CpuLoad);
            double clkLow = Avg(low, s => s.CpuClock), clkAll = Avg(withFps, s => s.CpuClock);
            int capped = low.Count(s => s.GpuPowerCap);
            string head = "Просадки: " + low.Count + " с из " + withFps.Count + " с FPS ниже " + N0(median * 0.7) + " (обычно " + N0(median) + ")";
            if (gpu >= 90)
                r.Add(new[] { "\uE7F8", head + " — упор в видеокарту",
                    "В эти секунды видеокарта загружена на " + N0(gpu) + "%" + (capped > low.Count / 2 ? " и упирается в лимит мощности (обычно для ноутбуков)" : "") + ". Снизь тени, сглаживание и разрешение, включи NVIDIA Reflex. Процессор тут не виноват.", "bad" });
            else if (core >= 88 || cpu >= 85)
                r.Add(new[] { "\uE950", head + " — упор в процессор",
                    "Видеокарта загружена лишь на " + N0(gpu) + "%, а самое загруженное ядро процессора — на " + N0(core) + "%: игра ждёт процессор. Закрой браузер и фоновые программы, проверь, что ноутбук на зарядке и в режиме «Производительность». Для CS2: две одинаковые планки памяти в двухканале дают заметный прирост 1% low.", "bad" });
            else if (!double.IsNaN(clkLow) && !double.IsNaN(clkAll) && clkLow < clkAll * 0.8)
                r.Add(new[] { "\uE945", head + " — процессор сбрасывает частоту",
                    "Во время просадок частота процессора падала до " + clkLow.ToString("0.0", CultureInfo.CurrentCulture) + " ГГц (в среднем " + clkAll.ToString("0.0", CultureInfo.CurrentCulture) + "). Причины: лимит мощности ноутбука, работа от батареи, энергосберегающий режим в утилите производителя, перегрев.", "bad" });
            else
                r.Add(new[] { "\uE916", head + " — ни процессор, ни видеокарта не загружены",
                    "Такие провалы обычно дают подгрузка шейдеров и карты (первые матчи после обновления), фоновые программы (браузер с видео, антивирус, обновления), оверлеи или нехватка памяти. Подожди, пока кэш шейдеров соберётся, закрой лишнее.", "bad" });
        }
        else if (withFps.Count >= 5)
            r.Add(new[] { "\uE73E", "FPS ровный — средний " + N0(avgFps) + ", 1% low " + N0(low1), "Серьёзных провалов нет.", "ok" });

        // single-frame stutters: frames over 2.5x the median frame time
        if (sortedFrames.Length > 500)
        {
            double medMs = sortedFrames[sortedFrames.Length / 2];
            int spikes = sortedFrames.Count(x => x > Math.Max(medMs * 2.5, 20));
            double perMin = spikes / Math.Max(1.0, withFps.Count / 60.0);
            if (perMin >= 6)
                r.Add(new[] { "\uE916", "Статтеры: " + Math.Round(perMin) + " рывков в минуту",
                    "Отдельные кадры длиннее " + Math.Round(Math.Max(medMs * 2.5, 20)) + " мс. Помогает ограничение FPS чуть ниже того, что ПК держит стабильно (в CS2 — fps_max), выключенные оверлеи Discord / Steam / NVIDIA и запуск игры с SSD.", "bad" });
        }
        double total = Benchmark.TotalRamGb(), ram = Max(samples, s => s.RamUsed);
        if (!double.IsNaN(ram) && ram > total * 0.9)
            r.Add(new[] { "\uE964", "Память почти закончилась — " + ram.ToString("0.0", CultureInfo.CurrentCulture) + " из " + Math.Round(total) + " ГБ",
                "Windows начинает сбрасывать данные на диск, отсюда фризы. Закрой браузер и лишние программы перед игрой.", "bad" });
        return r;
    }

    FrameworkElement InfoRow(string glyph, string title, string text, string severity)
    {
        var row = ListRow(null, glyph, title, null, null,
            severity == "bad" ? "важно" : severity == "ok" ? "норма" : null,
            severity == "bad" ? "ErrorContainer" : "SuccessContainer", severity == "bad" ? "OnErrorContainer" : "OnSuccessContainer", null);
        var sp = FindTextHost(row);
        if (sp != null && !string.IsNullOrEmpty(text))
        {
            var tb = new TextBlock { Text = text, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
            sp.Children.Add(tb);
        }
        return row;
    }

    /// The title column of a ListRow: wrap(StackPanel) -> Grid -> StackPanel in column 1.
    static StackPanel FindTextHost(FrameworkElement row)
    {
        var wrap = row as StackPanel;
        if (wrap == null) return null;
        foreach (var g in wrap.Children.OfType<Grid>())
            foreach (var sp in g.Children.OfType<StackPanel>()) if (Grid.GetColumn(sp) == 1) return sp;
        return null;
    }

    // ------------------------------------------------------------------ charts
    FrameworkElement Chart(string title, string[] names, string[] colors, double[][] series, double min, double max, string unit)
    {
        var card = new Border { Style = (Style)Res("OutlinedCard"), Margin = new Thickness(0, 0, 0, 12) };
        var sp = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var legend = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(legend, Dock.Right);
        for (int i = 0; i < names.Length; i++)
        {
            var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Margin = new Thickness(14, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Border.BackgroundProperty, colors[i]);
            var n = new TextBlock { Text = names[i], FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            n.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
            legend.Children.Add(dot); legend.Children.Add(n);
        }
        head.Children.Add(legend);
        var tt = new TextBlock { Text = title, FontSize = 15 };
        tt.SetResourceReference(TextBlock.ForegroundProperty, "OnSurface");
        head.Children.Add(tt);
        sp.Children.Add(head);

        double hi = max;
        if (double.IsNaN(hi))
        {
            var all = series.SelectMany(x => x).Where(x => !double.IsNaN(x)).ToList();
            hi = all.Count > 0 ? all.Max() * 1.1 : 100;
            if (hi <= min) hi = min + 10;
        }
        var canvas = new Canvas { Height = 140, ClipToBounds = true, Background = Brushes.Transparent };
        var top = new TextBlock { FontSize = 11, Text = Math.Round(hi) + unit };
        top.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
        var bottom = new TextBlock { FontSize = 11, Text = Math.Round(min) + unit };
        bottom.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
        double lo = min;
        canvas.SizeChanged += delegate
        {
            canvas.Children.Clear();
            double w = canvas.ActualWidth, h = canvas.ActualHeight;
            if (w <= 0) return;
            for (int g = 0; g <= 4; g++)
            {
                var line = new System.Windows.Shapes.Rectangle { Width = w, Height = 1, Opacity = g == 4 ? 1 : 0.5 };
                line.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "OutlineVariant");
                Canvas.SetTop(line, Math.Round(h * g / 4)); canvas.Children.Add(line);
            }
            for (int i = series.Length - 1; i >= 0; i--)
            {
                var d = series[i];
                if (d.Length < 2) continue;
                System.Windows.Shapes.Polyline pl = null;
                for (int k = 0; k < d.Length; k++)
                {
                    if (double.IsNaN(d[k])) { pl = null; continue; }
                    if (pl == null)
                    {
                        pl = new System.Windows.Shapes.Polyline { StrokeThickness = i == 0 ? 2 : 1.6, StrokeLineJoin = PenLineJoin.Round };
                        pl.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, colors[i]);
                        canvas.Children.Add(pl);
                    }
                    double y = h - (Math.Max(lo, Math.Min(hi, d[k])) - lo) / (hi - lo) * (h - 2) - 1;
                    pl.Points.Add(new Point(w * k / (d.Length - 1), y));
                }
            }
            Canvas.SetLeft(top, 4); Canvas.SetTop(top, 2); canvas.Children.Add(top);
            Canvas.SetLeft(bottom, 4); Canvas.SetTop(bottom, h - 16); canvas.Children.Add(bottom);
        };
        sp.Children.Add(canvas);
        card.Child = sp;
        return card;
    }

    // ------------------------------------------------------------------ demo (screenshots)
    void DemoMonitor()
    {
        var rnd = new Random(7);
        var l = new List<MonSample>();
        var frames = new List<float>();
        for (int i = 0; i < 600; i++)
        {
            bool dip = (i > 380 && i < 400) || (i > 520 && i < 532);
            double fps = dip ? 70 + rnd.NextDouble() * 25 : 195 + rnd.NextDouble() * 30;
            double temp = Math.Min(97, 72 + i * 0.045 + rnd.NextDouble() * 3);
            var s = new MonSample
            {
                T = i, Game = "cs2.exe", Fps = fps, Low1 = fps * 0.7, CpuLoad = 38 + rnd.NextDouble() * 10, CpuMaxCore = 70 + rnd.NextDouble() * 15,
                CpuClock = dip ? 2.6 + rnd.NextDouble() * 0.2 : 4.2 + rnd.NextDouble() * 0.3, CpuTemp = dip ? 97 : temp, CpuPower = dip ? 35 : 60,
                GpuLoad = dip ? 45 : 78 + rnd.NextDouble() * 12, GpuClock = 1700 + rnd.Next(80), GpuTemp = 68 + i * 0.01 + rnd.NextDouble() * 2, GpuPower = 95,
                RamUsed = 11.4 + rnd.NextDouble() * 0.4, CpuThermal = dip
            };
            l.Add(s);
            for (int f = 0; f < (int)fps; f++) frames.Add((float)(1000.0 / fps * (0.85 + rnd.NextDouble() * 0.3)));
        }
        E<TextBlock>("CsStatus").Text = "CS2 найдена: D:\\SteamLibrary\\steamapps\\common\\Counter-Strike Global Offensive\\game\\csgo\\cfg";
        RefreshCsNow();
        var demo = new List<SensorValue>();
        Action<string, string, double, string> d = (g, n, v, u) => demo.Add(new SensorValue(g, n, v, u));
        for (int pass = 0; pass < 2; pass++)
        {
            demo.Clear();
            double k = pass == 0 ? 0.9 : 1.05;
            d("Игра: cs2.exe", "FPS", 204 * k, ""); d("Игра: cs2.exe", "1% low (20 с)", 141 * k, ""); d("Игра: cs2.exe", "Время кадра", 4.9 / k, "мс");
            d("Процессор: 11th Gen Intel(R) Core(TM) i7-11800H @ 2.30GHz", "Загрузка общая", 43 * k, "%");
            d("Процессор: 11th Gen Intel(R) Core(TM) i7-11800H @ 2.30GHz", "Эффективная частота", 4.21 * k, "ГГц");
            d("Процессор: 11th Gen Intel(R) Core(TM) i7-11800H @ 2.30GHz", "Мощность пакета", 58 * k, "Вт");
            d("Память", "Занято", 11.4 * k, "ГБ"); d("Память", "Загрузка", 48 * k, "%");
            d("Видеокарта: NVIDIA GeForce RTX 3060 Laptop GPU", "Температура", 71 * k, "°C");
            d("Видеокарта: NVIDIA GeForce RTX 3060 Laptop GPU", "Загрузка ядра", 82 * k, "%");
            d("Видеокарта: NVIDIA GeForce RTX 3060 Laptop GPU", "Частота ядра", 1702 * k, "МГц");
            d("Видеокарта: NVIDIA GeForce RTX 3060 Laptop GPU", "Мощность", 93 * k, "Вт");
            d("Видеокарта: NVIDIA GeForce RTX 3060 Laptop GPU", "Видеопамять занято", 3.9 * k, "ГБ");
            d("HWiNFO · CPU [#0]: Intel Core i7-11800H: DTS", "Core Max", 88 * k, "°C");
            d("HWiNFO · CPU [#0]: Intel Core i7-11800H: DTS", "CPU Package", 86 * k, "°C");
            d("HWiNFO · CPU [#0]: Intel Core i7-11800H: DTS", "Core Thermal Throttling", pass, "Yes/No");
            d("HWiNFO · CPU [#0]: Intel Core i7-11800H: Enhanced", "IA Cores Power", 51 * k, "W");
            d("HWiNFO · CPU [#0]: Intel Core i7-11800H: Enhanced", "VID", 1.21 * k, "V");
            UpdateSensors(demo);
        }
        E<TextBlock>("MonSensorHint").Text = "Все датчики HWiNFO подключены: температуры ядер, напряжения, вентиляторы, лимиты мощности. Нажми на заголовок группы, чтобы свернуть её.";
        E<Button>("MonHwinfo").Visibility = Visibility.Collapsed;
        monitor.TempSource = "HWiNFO"; monitor.GpuSource = "nvidia-smi"; monitor.FpsSource = "PresentMon " + MonitorEngine.PmVersion;
        FillTiles(l[300]);
        E<TextBlock>("MonSources").Text = "Источники — FPS: PresentMon " + MonitorEngine.PmVersion + ", видеокарта: nvidia-smi, температуры: HWiNFO.";
        ShowMonResult(l, frames.ToArray(), Path.Combine(MonitorEngine.SessionDir, "session-20261213-214500.csv"));
    }

    // ================================================================== shooters tab
    readonly Dictionary<string, CheckBox> csOpts = new Dictionary<string, CheckBox>();
    bool csApplying;

    string CsLaunchOptions
    {
        get { return string.Join(" ", SteamLaunch.Options.Where(o => csOpts.ContainsKey(o.Token) && csOpts[o.Token].IsChecked == true).Select(o => o.Token)); }
    }

    static readonly string CsAutoexec = string.Join("\r\n", new[]
    {
        "// Ultimate Optimizer: autoexec.cfg для CS2",
        "// Подключается параметром запуска +exec autoexec",
        "",
        "// --- FPS ---",
        "fps_max 0          // без лимита. Если FPS скачет (200 -> 60), поставь лимит, который ПК держит",
        "                   // почти всегда, например fps_max 165: ровные кадры важнее пиковых цифр",
        "fps_max_ui 120     // лимит FPS в меню: видеокарта не греется зря",
        "cl_showfps 1       // счётчик FPS в углу (0 - выключить)",
        "engine_low_latency_sleep_after_client_tick true   // команда Valve: ровнее время кадра",
        "                   // вместе с лимитом fps_max и ниже задержка ввода",
        "",
        "// --- сеть ---",
        "rate 786432        // максимальная полоса, как «Без ограничений» в настройках",
        "",
        "echo \"Ultimate Optimizer: autoexec загружен\""
    }) + "\r\n";

    void InitShooters()
    {
        var optList = E<StackPanel>("CsOptList");
        var have = SteamLaunch.Split(SteamLaunch.Current() ?? "");
        foreach (var o in SteamLaunch.Options)
        {
            var sw = RowSwitch(o.On || have.Any(x => string.Equals(x, o.Token, StringComparison.OrdinalIgnoreCase)));
            csOpts[o.Token] = sw;
            sw.Checked += delegate { E<TextBox>("CsLaunch").Text = CsLaunchOptions; };
            sw.Unchecked += delegate { E<TextBox>("CsLaunch").Text = CsLaunchOptions; };
            var row = ListRow(null, "\uE756", o.Token + "  ·  " + o.Title, null, null, o.Recommended ? "рекомендуется" : null, "SuccessContainer", "OnSuccessContainer", sw);
            var host = FindTextHost(row);
            if (host != null)
            {
                var tb = new TextBlock { Text = o.Desc, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
                tb.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
                host.Children.Add(tb);
            }
            optList.Children.Add(row);
        }
        optList.Children.Add(InfoRow("\uE711", "Устаревшее из CS:GO удаляется",
            "При автоматическом применении из параметров убираются команды, которые в CS2 не работают или вредят: " +
            string.Join(" ", SteamLaunch.Dead) + ". Твои остальные параметры остаются.", null));
        FixFirstDivider(optList);
        E<TextBox>("CsLaunch").Text = CsLaunchOptions;
        RefreshCsNow();
        Click("CsApply", ConfirmLaunchApply);
        Click("CsOpenSteam", () =>
        {
            try { Clipboard.SetText(CsLaunchOptions); } catch { }
            try { SteamLaunch.OpenProperties(); Snack("Строка скопирована. В открывшихся свойствах CS2 вставь её в «Параметры запуска» (Ctrl+V)"); }
            catch { Snack("Steam не открылся — строка скопирована, вставь её вручную: CS2 → ⚙ → Свойства"); }
        });
        E<TextBox>("CsCfg").Text = CsAutoexec;
        Click("CsCopyLaunch", () => Copy(CsLaunchOptions, "Параметры запуска скопированы — вставь их в Steam"));
        Click("CsCopyCfg", () => Copy(CsAutoexec, "autoexec.cfg скопирован"));
        Click("CsWrite", WriteAutoexec);
        Click("CsOpenCfg", () => { var d = Cs2CfgDir(); if (d != null) OpenFolder(d); else Snack("CS2 не найдена в библиотеках Steam"); });
        Click("ShootProfile", () =>
        {
            var p = catalog.Profiles.FirstOrDefault(x => x.Id == "shooters");
            if (p == null) return;
            ApplySelection(catalog.ForProfile(p, lowRam));
            Navigate("NavOptimize");
            Snack("Выбран профиль «Шутеры» — нажми «Оптимизировать»");
        });
        var cfg = Cs2CfgDir();
        E<TextBlock>("CsStatus").Text = cfg != null ? "CS2 найдена: " + cfg
            : "CS2 не найдена в библиотеках Steam — команды можно скопировать и положить в папку cfg вручную.";

        var video = E<StackPanel>("CsVideo");
        foreach (var r in new[]
        {
            new[] { "Режим отображения", "Полноэкранный", "Самая низкая задержка. Оверлей мониторинга в нём не виден — смотри FPS через cl_showfps или запись." },
            new[] { "Вертикальная синхронизация", "Выключена", "V-Sync добавляет задержку. С монитором G-Sync / FreeSync ограничь FPS на 3 ниже частоты монитора." },
            new[] { "NVIDIA Reflex", "Включено", "Меньше задержка ввода. «Включено + форсаж» держит частоты видеокарты выше — на ноутбуке это лишний нагрев." },
            new[] { "Сглаживание", "CMAA2 или 2x MSAA", "4x и 8x MSAA заметно снижают FPS на средних видеокартах." },
            new[] { "Качество глобальных теней", "Высокое", "Видно тени соперников за углом. Если FPS не хватает — Среднее." },
            new[] { "Динамические тени", "Только важные", "Меньше теней от гранат и эффектов — плюс к FPS, тени игроков остаются." },
            new[] { "Модели, шейдеры, частицы", "Низкое", "Почти не влияет на видимость, но разгружает видеокарту." },
            new[] { "Фильтрация текстур", "Анизотропная 4x", "Практически бесплатно для FPS, а текстуры вдали чётче." },
            new[] { "Затенение (Ambient Occlusion)", "Выключено", "Красиво, но стоит FPS и ничего не даёт в игре." },
            new[] { "HDR", "Производительность", "Режим «Качество» тяжелее для видеокарты." },
            new[] { "FidelityFX Super Resolution", "Выключено", "Мыльная картинка. Только на очень слабой видеокарте — «Качество»." },
            new[] { "Повышенный контраст игроков", "Включено", "Соперников лучше видно на фоне карты, FPS теряется совсем немного." },
        }) video.Children.Add(SettingRow(r[0], r[1], r[2]));
        FixFirstDivider(video);

        var valo = E<StackPanel>("ValoList");
        foreach (var r in new[]
        {
            new[] { "Консольных команд нет", "Только меню", "В VALORANT у игроков нет консоли, всё настраивается в меню «Видео» и «Управление». Античит Vanguard оптимизатор не трогает." },
            new[] { "Многопоточный рендеринг", "Включено", "Главная настройка для FPS на процессорах с 4+ ядрами." },
            new[] { "Ограничение FPS", "В меню 60–120, в игре — стабильное значение", "«Ограничивать FPS всегда» на уровне, который ПК держит почти всегда — меньше рывков." },
            new[] { "NVIDIA Reflex", "Включено", "«Включено + форсаж» — если видеокарта не загружена на 100% (упор в процессор)." },
            new[] { "Материалы, текстуры, детали, интерфейс", "Низкое", "Для соревновательной игры высокое качество не нужно." },
            new[] { "Виньетка, V-Sync, улучшение чёткости, блум, искажения, тени", "Выключено", "Всё это стоит FPS или добавляет задержку." },
            new[] { "Сглаживание / анизотропная фильтрация", "MSAA 2x / 4x", "Баланс между чёткостью и FPS." },
            new[] { "Буфер необработанного ввода", "Включено", "Меньше задержка мыши с частотой опроса 1000 Гц и выше." },
        }) valo.Children.Add(SettingRow(r[0], r[1], r[2]));
        FixFirstDivider(valo);

        var tips = E<StackPanel>("StutterList");
        foreach (var r in new[]
        {
            new[] { "\uE9D9", "Запиши сессию на вкладке «Мониторинг»", "Разбор покажет причину: перегрев, упор в процессор или видеокарту, игра на встроенной графике, фоновые фризы." },
            new[] { "\uE83F", "Ноутбук: зарядка и режим производительности", "От батареи и в тихом режиме процессор и видеокарта урезают мощность в разы. Если есть MUX-переключатель — режим «Только дискретная графика»." },
            new[] { "\uE964", "Две одинаковые планки памяти", "Комплект 16 + 8 ГБ работает в двухканале лишь частично — в CS2 это заметно по 1% low. Лучше 2 × 8 или 2 × 16." },
            new[] { "\uE7F8", "Кэш шейдеров", "Первые матчи после обновления драйвера или игры дёргаются, пока собирается кэш. Профиль NVIDIA оптимизатора снимает лимит кэша." },
            new[] { "\uE8A7", "Оверлеи и фоновые программы", "Выключи оверлеи Discord, Steam и NVIDIA, закрой браузер с видео. Запись Game DVR уже выключена твиком." },
            new[] { "\uE916", "Ограничь FPS", "Ровные 1% low важнее средних цифр: лимит чуть ниже того, что ПК держит стабильно, убирает рывки и снижает нагрев." },
        }) tips.Children.Add(InfoRow(r[0], r[1], r[2], null));
        FixFirstDivider(tips);
    }

    void RefreshCsNow()
    {
        var cur = screenshotMode ? "-novid -tickrate 128 +fps_max 0" : SteamLaunch.Current();
        var dead = cur == null ? new List<string>() : SteamLaunch.DeadIn(cur);
        E<TextBlock>("CsNow").Text = cur == null ? "Steam-аккаунты на этом ПК не найдены — доступен только ручной способ."
            : "Сейчас в Steam: " + (cur == "" ? "пусто" : cur) + (dead.Count > 0 ? "  ·  не работают в CS2: " + string.Join(", ", dead) : "");
    }

    void ConfirmLaunchApply()
    {
        if (csApplying) return;
        if (SteamLaunch.Configs().Count == 0) { Snack("Steam-аккаунты не найдены — используй «Вручную»"); return; }
        if (SteamLaunch.GameRunning()) { Snack("Сначала закрой CS2"); return; }
        string opts = CsLaunchOptions;
        Action run = () =>
        {
            csApplying = true;
            E<Button>("CsApply").IsEnabled = false;
            Background<int>(false, () => SteamLaunch.Apply(SteamLaunch.Split(opts), msg => root.Dispatcher.BeginInvoke((Action)(() => Snack(msg)))), (n, ex) =>
            {
                csApplying = false;
                E<Button>("CsApply").IsEnabled = true;
                RefreshCsNow();
                if (ex != null) Snack("Не получилось: " + ex.Message + ". Можно вручную", "Вручную", () => { try { Clipboard.SetText(opts); SteamLaunch.OpenProperties(); } catch { } });
                else Snack("Готово: параметры записаны в " + n + (n == 1 ? " аккаунт" : n < 5 ? " аккаунта" : " аккаунтов") + " Steam. Бэкап — localconfig.vdf.uo-bak");
            });
        };
        if (SteamLaunch.SteamRunning())
            Dialog("\uE7FC", "Закрыть Steam?",
                "Steam хранит параметры запуска у себя и перезаписывает файл при выходе, поэтому его нужно закрыть. Закроем Steam, впишем «" + opts + "» в CS2 для всех аккаунтов на этом ПК (старые настройки сохранятся в бэкап) и запустим Steam снова. Загрузки в Steam приостановятся.",
                "Закрыть и применить", run, false);
        else run();
    }

    FrameworkElement SettingRow(string name, string value, string why)
    {
        var right = new TextBlock { Text = value, FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0),
                                    TextAlignment = TextAlignment.Right, MaxWidth = 260, TextWrapping = TextWrapping.Wrap };
        right.SetResourceReference(TextBlock.ForegroundProperty, "Primary");
        var row = ListRow(null, "\uE713", name, null, null, null, null, null, right);
        var sp = FindTextHost(row);
        if (sp != null)
        {
            var tb = new TextBlock { Text = why, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "OnSurfaceVariant");
            sp.Children.Add(tb);
        }
        return row;
    }

    void Copy(string text, string done)
    {
        try { Clipboard.SetText(text); Snack(done); } catch { Snack("Не удалось скопировать — буфер обмена занят"); }
    }

    /// game\csgo\cfg of CS2 in any Steam library, or null.
    static string Cs2CfgDir()
    {
        try
        {
            string steam = null;
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) if (k != null) steam = k.GetValue("SteamPath") as string;
            if (steam == null) return null;
            steam = steam.Replace('/', '\\');
            var libs = new List<string> { steam };
            string vdf = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\"")) libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            foreach (var l in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string cfg = Path.Combine(l, @"steamapps\common\Counter-Strike Global Offensive\game\csgo\cfg");
                if (Directory.Exists(cfg)) return cfg;
            }
        }
        catch { }
        return null;
    }

    void WriteAutoexec()
    {
        var dir = Cs2CfgDir();
        if (dir == null) { Snack("CS2 не найдена в библиотеках Steam — скопируй команды и положи файл вручную"); return; }
        try
        {
            string path = Path.Combine(dir, "autoexec.cfg");
            if (File.Exists(path))
            {
                string old = File.ReadAllText(path);
                if (old == CsAutoexec) { Snack("autoexec.cfg уже записан"); return; }
                File.Copy(path, Path.Combine(dir, "autoexec.cfg.bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")), false);
            }
            File.WriteAllText(path, CsAutoexec, new UTF8Encoding(false));
            Copy(CsLaunchOptions, "autoexec.cfg записан (старый сохранён как .bak). Параметры запуска скопированы — вставь их в Steam");
        }
        catch (Exception e) { Snack("Не удалось записать: " + e.Message); }
    }
}

/// Small click-through, always-on-top FPS / load / temperature panel in a screen corner.
class GameOverlay : Window
{
    readonly TextBlock text;
    IntPtr hwnd;
    public int Corner;          // 0 top-left, 1 top-right, 2 bottom-left, 3 bottom-right
    public bool Detailed;

    public GameOverlay()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        Topmost = true; ShowInTaskbar = false; ShowActivated = false; Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight; Left = 8; Top = 8;
        text = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White, LineHeight = 18 };
        Content = new Border { Background = new SolidColorBrush(Color.FromArgb(0xA8, 0, 0, 0)), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6), Child = text };
        text.Text = "FPS  —";
        SourceInitialized += delegate
        {
            hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x20 | 0x80000 | 0x80 | 0x08000000);   // TRANSPARENT | LAYERED | TOOLWINDOW | NOACTIVATE
        };
        SizeChanged += delegate { Place(); };
    }

    /// Corner of the primary screen (whole screen, not the work area: games cover the taskbar).
    public void Place()
    {
        double w = SystemParameters.PrimaryScreenWidth, h = SystemParameters.PrimaryScreenHeight, m = 8;
        Left = Corner == 1 || Corner == 3 ? w - ActualWidth - m : m;
        Top = Corner >= 2 ? h - ActualHeight - m : m;
    }

    static readonly Brush Hot = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B)), Dim = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xB8)),
                          Fps = new SolidColorBrush(Color.FromRgb(0x7C, 0xFC, 0x9A));

    public void Update(MonSample s)
    {
        text.Inlines.Clear();
        var inv = CultureInfo.InvariantCulture;
        Func<double, string> n = v => double.IsNaN(v) || double.IsInfinity(v) ? "—" : Math.Round(v).ToString(inv);
        Action<string, Brush> add = (t, b) => text.Inlines.Add(new Run(t) { Foreground = b ?? Brushes.White });
        bool game = !double.IsNaN(s.Fps);
        if (game)
        {
            add("FPS ", Dim); add(n(s.Fps).PadRight(4), Fps); add("  1% ", Dim); add(n(s.Low1), null);
            if (Detailed) { add("  " + (1000 / s.Fps).ToString("0.0", inv) + "ms", Dim); }
            add("\n", null);
        }
        add("CPU ", Dim); add((n(s.CpuLoad) + "%").PadRight(5), null);
        add(" " + n(s.CpuTemp) + "°", s.CpuThermal || s.CpuTemp >= 95 ? Hot : null);
        if (Detailed)
        {
            if (!double.IsNaN(s.CpuClock)) add("  " + s.CpuClock.ToString("0.0", inv) + "GHz", Dim);
            if (!double.IsNaN(s.CpuPower)) add("  " + n(s.CpuPower) + "W", Dim);
            add("  max " + n(s.CpuMaxCore) + "%", Dim);
        }
        add("\nGPU ", Dim); add((n(s.GpuLoad) + "%").PadRight(5), null);
        add(" " + n(s.GpuTemp) + "°", s.GpuThermal || s.GpuTemp >= 87 ? Hot : null);
        if (Detailed)
        {
            if (!double.IsNaN(s.GpuClock)) add("  " + n(s.GpuClock) + "MHz", Dim);
            if (!double.IsNaN(s.GpuPower)) add("  " + n(s.GpuPower) + "W", s.GpuPowerCap ? Hot : Dim);
            if (!double.IsNaN(s.VramUsed)) add("\nVRAM ", Dim);
            if (!double.IsNaN(s.VramUsed)) add(s.VramUsed.ToString("0.0", inv) + "/" + s.VramTotal.ToString("0", inv) + "GB", null);
            add("\nRAM  ", Dim); add(s.RamUsed.ToString("0.0", inv) + "/" + Math.Round(Benchmark.TotalRamGb()).ToString(inv) + "GB", null);
        }
        if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // stay above the game
    }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
