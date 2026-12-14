// In-game monitoring: FPS and frame times (PresentMon / ETW), CPU and GPU load, clocks and temperatures.
// Sources, best first:
//   FPS          PresentMon console build (Intel, MIT), downloaded on first use and checked against a pinned SHA-256.
//                It reads DXGI/D3D/Vulkan present events through ETW: nothing is injected into the game, anti-cheats don't care.
//   CPU load     GetSystemTimes + per-core NtQuerySystemInformation (max core shows a single-thread limit)
//   CPU clock    "Processor Information" counters (effective clock incl. turbo)
//   temperatures HWiNFO shared memory if HWiNFO runs with "Shared Memory Support"; otherwise ACPI thermal zone (approximate)
//   GPU          nvidia-smi for NVIDIA (load, clocks, temperature, power, throttle reasons); "GPU Engine" counters for others
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

class MonSample
{
    public double T;                                   // seconds since the session start
    public string Game;                                // process that rendered the most frames ("" = none)
    public double Fps = double.NaN, Low1 = double.NaN, FrameMax = double.NaN;   // Low1: 1% low over the last 20 s
    public double CpuLoad = double.NaN, CpuMaxCore = double.NaN, CpuClock = double.NaN, CpuTemp = double.NaN, CpuPower = double.NaN;
    public double GpuLoad = double.NaN, GpuClock = double.NaN, GpuTemp = double.NaN, GpuPower = double.NaN;
    public double GameGpuLoad = double.NaN;            // the game's own 3D load on any adapter (iGPU check)
    public double RamUsed = double.NaN;
    public double VramUsed = double.NaN, VramTotal = double.NaN;   // GB
    public bool CpuThermal, GpuThermal, GpuPowerCap;
    public bool GameInFront;                           // the foreground window is presenting frames (overlay "only in games")
    public List<SensorValue> Sensors = new List<SensorValue>();
}

/// One row of the HWiNFO-like sensor table.
class SensorValue
{
    public string Group, Name, Unit;
    public double Value;
    public SensorValue(string g, string n, double v, string u) { Group = g; Name = n; Value = v; Unit = u; }
}

class MonitorEngine
{
    public const string PmVersion = "2.6.1";
    const string PmUrl = "https://github.com/GameTechDev/PresentMon/releases/download/v2.6.1/PresentMon-2.6.1-x64.exe";
    const string PmSha = "809c339627136cb618b1c702a330045614d90bed42a9a4c74f0d817d8142845a";
    const string Session = "UltimateOptimizer";

    public static string ToolDir { get { return Path.Combine(Program.DataDir, "tools"); } }
    public static string PmPath { get { return Path.Combine(ToolDir, "PresentMon-" + PmVersion + "-x64.exe"); } }
    public static string SessionDir { get { return Path.Combine(Program.DataDir, "monitor"); } }

    public event Action<MonSample> Sampled;
    public string FpsSource = "", TempSource = "", GpuSource = "", Error;
    public bool Running { get { return thread != null; } }
    public volatile bool Record;                                    // collect FrameTimes for a session report
    public readonly List<float> FrameTimes = new List<float>();    // the game's frame times, whole session (ms)

    Thread thread;
    volatile bool stop;
    Process pm, smi;
    readonly object gate = new object();
    readonly Dictionary<string, List<float>> frames = new Dictionary<string, List<float>>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> pids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    string[] smiLast;
    DateTime smiTime;

    static MonitorEngine()
    {
        try { NotGames.Add(Process.GetCurrentProcess().ProcessName + ".exe"); } catch { }
    }

    static readonly HashSet<string> NotGames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "UltimateOptimizer.exe", "explorer.exe", "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "browser.exe",
        "Discord.exe", "steamwebhelper.exe", "obs64.exe", "Telegram.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
        "SearchHost.exe", "TextInputHost.exe", "ApplicationFrameHost.exe", "msedgewebview2.exe", "NVIDIA Overlay.exe", "Overwolf.exe",
        "RiotClientUx.exe", "RiotClientUxRender.exe", "EpicGamesLauncher.exe", "Spotify.exe", "Code.exe", "Widgets.exe"
    };

    // ------------------------------------------------------------------ PresentMon download
    public static bool PmReady() { return File.Exists(PmPath); }

    /// Downloads PresentMon once (about 1 MB) and verifies it; throws with a readable message on failure.
    public static void DownloadPm(Action<int> progress)
    {
        Directory.CreateDirectory(ToolDir);
        string tmp = PmPath + ".part";
        Updater.EnableTls();
        var r = (HttpWebRequest)WebRequest.Create(PmUrl);
        r.UserAgent = "UltimateOptimizer/" + BuildInfo.Version;
        r.Timeout = 30000;
        using (var resp = r.GetResponse())
        using (var src = resp.GetResponseStream())
        using (var dst = File.Create(tmp))
        {
            long total = resp.ContentLength, done = 0;
            var buf = new byte[65536];
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                dst.Write(buf, 0, n); done += n;
                if (progress != null && total > 0) progress((int)(done * 100 / total));
            }
        }
        string got;
        using (var sha = SHA256.Create())
        using (var f = File.OpenRead(tmp))
            got = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        if (got != PmSha) { try { File.Delete(tmp); } catch { } throw new InvalidDataException("контрольная сумма PresentMon не совпала — файл удалён"); }
        if (File.Exists(PmPath)) File.Delete(PmPath);
        File.Move(tmp, PmPath);
    }

    // ------------------------------------------------------------------ start / stop
    public void Start()
    {
        if (thread != null) return;
        stop = false; Error = null;
        lock (gate) { frames.Clear(); pids.Clear(); }
        StartPresentMon();
        StartSmi(true);
        thread = new Thread(Loop) { IsBackground = true, Name = "monitor", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public void ResetRecording() { lock (gate) FrameTimes.Clear(); }

    public float[] RecordedFrames() { lock (gate) return FrameTimes.ToArray(); }

    public void Stop()
    {
        stop = true;
        var t = thread;
        thread = null;
        if (t != null) t.Join(3000);
        Kill(ref pm); Kill(ref smi);
        if (PmReady())
            try
            {
                // free the ETW session right away (a killed PresentMon leaves it to the next --stop_existing_session)
                var p = Process.Start(new ProcessStartInfo(PmPath, "--terminate_existing_session --session_name " + Session)
                        { UseShellExecute = false, CreateNoWindow = true });
                if (p != null && !p.WaitForExit(3000)) p.Kill();
            }
            catch { }
    }

    static void Kill(ref Process p)
    {
        var x = p; p = null;
        if (x == null) return;
        try { if (!x.HasExited) x.Kill(); } catch { }
        try { x.Dispose(); } catch { }
    }

    void StartPresentMon()
    {
        if (!PmReady()) { FpsSource = ""; return; }
        try
        {
            var psi = new ProcessStartInfo(PmPath,
                "--output_stdout --no_console_stats --stop_existing_session --session_name " + Session +
                " --v1_metrics --no_track_display --no_track_input --no_track_gpu")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            pm = Process.Start(psi);
            var p = pm;
            p.ErrorDataReceived += (s, e) => { };
            p.BeginErrorReadLine();
            new Thread(() => ReadPresentMon(p)) { IsBackground = true, Name = "presentmon" }.Start();
            FpsSource = "PresentMon " + PmVersion;
        }
        catch (Exception e) { FpsSource = ""; Error = "PresentMon не запустился: " + e.Message; }
    }

    void ReadPresentMon(Process p)
    {
        int iApp = -1, iPid = -1, iMs = -1;
        try
        {
            string line;
            while (!stop && (line = p.StandardOutput.ReadLine()) != null)
            {
                var c = line.Split(',');
                if (iApp < 0)
                {
                    for (int i = 0; i < c.Length; i++)
                    {
                        var h = c[i].Trim();
                        if (h.Equals("Application", StringComparison.OrdinalIgnoreCase)) iApp = i;
                        else if (h.Equals("ProcessID", StringComparison.OrdinalIgnoreCase)) iPid = i;
                        else if (h.Equals("msBetweenPresents", StringComparison.OrdinalIgnoreCase) || h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase)) iMs = i;
                    }
                    if (iMs < 0) iApp = -1;           // not the header yet (warnings are printed first)
                    continue;
                }
                if (c.Length <= Math.Max(iApp, iMs)) continue;
                float ms;
                if (!float.TryParse(c[iMs], NumberStyles.Float, CultureInfo.InvariantCulture, out ms) || ms <= 0 || ms > 5000) continue;
                string app = c[iApp];
                if (NotGames.Contains(app)) continue;
                lock (gate)
                {
                    List<float> l;
                    if (!frames.TryGetValue(app, out l)) frames[app] = l = new List<float>();
                    l.Add(ms);
                    int pid;
                    if (iPid >= 0 && int.TryParse(c[iPid], out pid)) pids[app] = pid;
                }
            }
        }
        catch { }
        if (!stop && Error == null) Error = "PresentMon остановился — FPS не считается. Нужны права администратора, и не должен быть запущен другой захват ETW.";
    }

    // ------------------------------------------------------------------ nvidia-smi
    static string SmiPath()
    {
        foreach (var p in new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe") })
            if (File.Exists(p)) return p;
        return null;
    }

    bool smiFull;
    void StartSmi(bool full)
    {
        var exe = SmiPath();
        if (exe == null) return;
        smiFull = full;
        string q = full
            ? "temperature.gpu,utilization.gpu,clocks.gr,power.draw,clocks_throttle_reasons.hw_thermal_slowdown,clocks_throttle_reasons.sw_thermal_slowdown,clocks_throttle_reasons.sw_power_cap," +
              "utilization.memory,clocks.mem,memory.used,memory.total,fan.speed,power.limit,pstate,name"
            : "temperature.gpu,utilization.gpu,clocks.gr,power.draw";
        try
        {
            smi = Process.Start(new ProcessStartInfo(exe, "--query-gpu=" + q + " --format=csv,noheader,nounits -lms 1000")
                  { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            var p = smi;
            p.ErrorDataReceived += (s, e) => { };
            p.BeginErrorReadLine();
            new Thread(() =>
            {
                bool got = false;
                try
                {
                    string line;
                    while (!stop && (line = p.StandardOutput.ReadLine()) != null)
                    {
                        var c = line.Split(',').Select(x => x.Trim()).ToArray();
                        if (c.Length < 4) continue;
                        got = true;
                        lock (gate) { smiLast = c; smiTime = DateTime.UtcNow; }
                    }
                }
                catch { }
                if (!got && full && !stop) StartSmi(false);   // older driver: no throttle-reason fields
            }) { IsBackground = true, Name = "nvidia-smi" }.Start();
            GpuSource = "nvidia-smi";
        }
        catch { }
    }

    static double Num(string s)
    {
        double v;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : double.NaN;
    }

    // ------------------------------------------------------------------ sampling loop
    void Loop()
    {
        var sw = Stopwatch.StartNew();
        var cpu = new CpuMeter();
        var hw = new HwInfo();
        var engines = new GpuEngines();
        PerformanceCounter perf = null, freq = null;
        try
        {
            perf = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
            freq = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total", true);
            perf.NextValue();
        }
        catch { perf = null; }
        var zones = ThermalZones();
        var sys = new SysSensors();
        var recent = new Queue<float[]>();
        long next = 1000;
        while (!stop)
        {
            long wait = next - sw.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep((int)Math.Min(wait, 200));
            if (sw.ElapsedMilliseconds < next) continue;
            next += 1000;
            var s = new MonSample { T = Math.Round(sw.Elapsed.TotalSeconds) };
            try
            {
                cpu.Sample(out s.CpuLoad, out s.CpuMaxCore);
                if (perf != null) try { s.CpuClock = perf.NextValue() / 100.0 * freq.NextValue() / 1000.0; } catch { }
                s.RamUsed = Benchmark.UsedRamGb();

                // frames of the last second -> the game is the foreground process if it presents, otherwise the busiest one
                int gamePid = 0;
                lock (gate)
                {
                    string game = null;
                    int fg = ForegroundPid();
                    foreach (var kv in pids) if (kv.Value == fg && frames.ContainsKey(kv.Key) && frames[kv.Key].Count > 0) { game = kv.Key; s.GameInFront = true; }
                    if (game == null)
                        foreach (var kv in frames) if (kv.Value.Count > 0 && (game == null || kv.Value.Count > frames[game].Count)) game = kv.Key;
                    if (game != null)
                    {
                        var l = frames[game];
                        double sum = l.Sum(x => (double)x);
                        s.Game = game;
                        s.Fps = sum > 0 ? l.Count * 1000.0 / sum : double.NaN;
                        s.FrameMax = l.Max();
                        if (Record) FrameTimes.AddRange(l);
                        recent.Enqueue(l.ToArray());
                        if (recent.Count > 20) recent.Dequeue();
                        var all = recent.SelectMany(x => x).ToArray();
                        Array.Sort(all);
                        if (all.Length >= 50) s.Low1 = 1000.0 / all[(int)(all.Length * 0.99)];
                        pids.TryGetValue(game, out gamePid);
                    }
                    foreach (var l in frames.Values) l.Clear();
                }

                // GPU: nvidia-smi, then HWiNFO / engine counters
                string[] c = null;
                lock (gate) if (smiLast != null && (DateTime.UtcNow - smiTime).TotalSeconds < 3) c = smiLast;
                if (c != null)
                {
                    s.GpuTemp = Num(c[0]); s.GpuLoad = Num(c[1]); s.GpuClock = Num(c[2]); s.GpuPower = Num(c[3]);
                    if (smiFull && c.Length >= 7)
                    {
                        s.GpuThermal = c[4].StartsWith("Active", StringComparison.OrdinalIgnoreCase) || c[5].StartsWith("Active", StringComparison.OrdinalIgnoreCase);
                        s.GpuPowerCap = c[6].StartsWith("Active", StringComparison.OrdinalIgnoreCase);
                    }
                    string g = "Видеокарта: " + (smiFull && c.Length >= 15 && c[14] != "" ? c[14] : "NVIDIA");
                    var L = s.Sensors;
                    L.Add(new SensorValue(g, "Температура", s.GpuTemp, "°C"));
                    L.Add(new SensorValue(g, "Загрузка ядра", s.GpuLoad, "%"));
                    L.Add(new SensorValue(g, "Частота ядра", s.GpuClock, "МГц"));
                    L.Add(new SensorValue(g, "Мощность", s.GpuPower, "Вт"));
                    if (smiFull && c.Length >= 15)
                    {
                        s.VramUsed = Num(c[9]) / 1024; s.VramTotal = Num(c[10]) / 1024;
                        L.Add(new SensorValue(g, "Лимит мощности", Num(c[12]), "Вт"));
                        L.Add(new SensorValue(g, "Загрузка контроллера памяти", Num(c[7]), "%"));
                        L.Add(new SensorValue(g, "Частота памяти", Num(c[8]), "МГц"));
                        L.Add(new SensorValue(g, "Видеопамять занято", s.VramUsed, "ГБ"));
                        L.Add(new SensorValue(g, "Видеопамять всего", s.VramTotal, "ГБ"));
                        L.Add(new SensorValue(g, "Вентилятор", Num(c[11]), "%"));
                        double ps = Num(c[13].TrimStart('P'));
                        L.Add(new SensorValue(g, "Режим питания (P-state)", ps, ""));
                        L.Add(new SensorValue(g, "Троттлинг по температуре", s.GpuThermal ? 1 : 0, "да/нет"));
                        L.Add(new SensorValue(g, "Упор в лимит мощности", s.GpuPowerCap ? 1 : 0, "да/нет"));
                    }
                }
                double total, game3d;
                engines.Sample(gamePid, out total, out game3d);
                s.GameGpuLoad = game3d;
                if (double.IsNaN(s.GpuLoad)) s.GpuLoad = total;

                if (hw.Read())
                {
                    TempSource = "HWiNFO";
                    s.CpuTemp = hw.CpuTemp; s.CpuPower = hw.CpuPower; s.CpuThermal = hw.CpuThrottle;
                    if (double.IsNaN(s.GpuTemp)) s.GpuTemp = hw.GpuTemp;
                    if (double.IsNaN(s.GpuLoad)) s.GpuLoad = hw.GpuLoad;
                    if (hw.GpuThermal) s.GpuThermal = true;
                    if (hw.GpuPowerLimit) s.GpuPowerCap = true;
                }
                else
                {
                    TempSource = "";
                    double t = double.NaN;
                    foreach (var z in zones) try { double v = z.NextValue() - 273.15; if (v > 5 && v < 120 && !(v <= t)) t = v; } catch { }
                    if (!double.IsNaN(t)) { s.CpuTemp = Math.Round(t); TempSource = "ACPI"; }
                }
                if (GpuSource == "" && !double.IsNaN(s.GpuLoad)) GpuSource = "счётчики Windows";

                // the rest of the sensor table: game, CPU, memory, GPU engines, disks, network, battery, HWiNFO
                var top = new List<SensorValue>();
                if (!string.IsNullOrEmpty(s.Game))
                {
                    string g = "Игра: " + s.Game;
                    top.Add(new SensorValue(g, "FPS", s.Fps, ""));
                    top.Add(new SensorValue(g, "1% low (20 с)", s.Low1, ""));
                    top.Add(new SensorValue(g, "Время кадра", 1000 / s.Fps, "мс"));
                    top.Add(new SensorValue(g, "Самый долгий кадр", s.FrameMax, "мс"));
                    top.Add(new SensorValue(g, "Загрузка GPU игрой", s.GameGpuLoad, "%"));
                }
                sys.Collect(top, s, cpu);
                s.Sensors.InsertRange(0, top);
                sys.Collect2(s.Sensors, engines);
                if (TempSource == "HWiNFO") s.Sensors.AddRange(hw.All);
            }
            catch { }
            var h = Sampled;
            if (h != null) try { h(s); } catch { }
        }
        hw.Dispose();
    }

    static List<PerformanceCounter> ThermalZones()
    {
        var l = new List<PerformanceCounter>();
        try
        {
            var cat = new PerformanceCounterCategory("Thermal Zone Information");
            foreach (var i in cat.GetInstanceNames()) l.Add(new PerformanceCounter("Thermal Zone Information", "Temperature", i, true));
        }
        catch { }
        return l;
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);
    static int ForegroundPid()
    {
        int pid;
        try { GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid; } catch { return 0; }
    }

    // ------------------------------------------------------------------ session file
    public static string SaveCsv(List<MonSample> samples)
    {
        Directory.CreateDirectory(SessionDir);
        string path = Path.Combine(SessionDir, "session-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv");
        var inv = CultureInfo.InvariantCulture;
        Func<double, string> f = v => double.IsNaN(v) ? "" : v.ToString("0.#", inv);
        var sb = new StringBuilder("time_s;game;fps;frame_max_ms;cpu_load;cpu_max_core;cpu_ghz;cpu_temp;cpu_w;gpu_load;gpu_mhz;gpu_temp;gpu_w;ram_gb;cpu_throttle;gpu_thermal;gpu_powercap\r\n");
        foreach (var s in samples)
            sb.Append(string.Join(";", new[] { f(s.T), s.Game ?? "", f(s.Fps), f(s.FrameMax), f(s.CpuLoad), f(s.CpuMaxCore), s.CpuClock.ToString("0.00", inv).Replace("NaN", ""),
                f(s.CpuTemp), f(s.CpuPower), f(s.GpuLoad), f(s.GpuClock), f(s.GpuTemp), f(s.GpuPower), f(s.RamUsed),
                s.CpuThermal ? "1" : "0", s.GpuThermal ? "1" : "0", s.GpuPowerCap ? "1" : "0" })).Append("\r\n");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        return path;
    }
}

/// Total and busiest-core CPU load between two calls.
class CpuMeter
{
    [StructLayout(LayoutKind.Sequential)]
    struct CoreTimes { public long Idle, Kernel, User, Dpc, Interrupt; public uint Count; }

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int cls, [Out] CoreTimes[] info, int len, out int ret);

    CoreTimes[] prev;
    public double[] Cores = new double[0];

    CoreTimes[] Read()
    {
        int n = Environment.ProcessorCount;
        var a = new CoreTimes[n];
        int ret;
        return NtQuerySystemInformation(8, a, n * Marshal.SizeOf(typeof(CoreTimes)), out ret) == 0 ? a : null;
    }

    public void Sample(out double total, out double maxCore)
    {
        total = maxCore = double.NaN;
        var cur = Read();
        if (cur != null && prev != null)
        {
            double busy = 0, all = 0, max = 0;
            var cores = new double[cur.Length];
            for (int i = 0; i < cur.Length; i++)
            {
                double t = (cur[i].Kernel - prev[i].Kernel) + (cur[i].User - prev[i].User);   // kernel includes idle
                double idle = cur[i].Idle - prev[i].Idle;
                if (t <= 0) continue;
                double load = Math.Max(0, Math.Min(100, (t - idle) * 100 / t));
                cores[i] = load;
                if (load > max) max = load;
                busy += t - idle; all += t;
            }
            if (all > 0) { total = busy * 100 / all; maxCore = max; Cores = cores; }
        }
        prev = cur;
    }
}

/// "GPU Engine" counters: total 3D load (busiest adapter) and the game's own 3D load across all adapters.
class GpuEngines
{
    readonly Dictionary<string, PerformanceCounter> counters = new Dictionary<string, PerformanceCounter>();
    public Dictionary<string, double> Types = new Dictionary<string, double>();     // engine type -> load of the busiest adapter
    DateTime refreshed = DateTime.MinValue;
    bool broken;

    public void Sample(int gamePid, out double total, out double game)
    {
        total = game = double.NaN;
        if (broken) return;
        try
        {
            if ((DateTime.UtcNow - refreshed).TotalSeconds > 5)
            {
                refreshed = DateTime.UtcNow;
                var names = new HashSet<string>(new PerformanceCounterCategory("GPU Engine").GetInstanceNames().Where(n => n.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase) >= 0));
                foreach (var gone in counters.Keys.Where(k => !names.Contains(k)).ToList()) { counters[gone].Dispose(); counters.Remove(gone); }
                foreach (var n in names) if (!counters.ContainsKey(n)) { var pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true); pc.NextValue(); counters[n] = pc; }
            }
            var perAdapter = new Dictionary<string, double>();
            var perType = new Dictionary<string, double>();          // "luid|type" -> sum
            double g = 0;
            string tag = "pid_" + gamePid + "_";
            foreach (var kv in counters)
            {
                double v;
                try { v = kv.Value.NextValue(); } catch { continue; }
                int a = kv.Key.IndexOf("luid_", StringComparison.Ordinal), b = kv.Key.IndexOf("_phys", StringComparison.Ordinal);
                string luid = a >= 0 && b > a ? kv.Key.Substring(a, b - a) : "";
                int e = kv.Key.LastIndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
                string type = e >= 0 ? kv.Key.Substring(e + 8) : "";
                double cur;
                perType.TryGetValue(luid + "|" + type, out cur);
                perType[luid + "|" + type] = cur + v;
                if (!type.Equals("3D", StringComparison.OrdinalIgnoreCase)) continue;
                perAdapter.TryGetValue(luid, out cur);
                perAdapter[luid] = cur + v;
                if (gamePid > 0 && kv.Key.StartsWith(tag, StringComparison.Ordinal)) g += v;
            }
            if (perAdapter.Count > 0) total = Math.Min(100, perAdapter.Values.Max());
            Types = perType.GroupBy(kv => kv.Key.Substring(kv.Key.IndexOf('|') + 1), StringComparer.OrdinalIgnoreCase)
                           .ToDictionary(x => x.Key, x => Math.Min(100, x.Max(kv => kv.Value)), StringComparer.OrdinalIgnoreCase);
            if (gamePid > 0) game = Math.Min(100, g);
        }
        catch { broken = true; }
    }
}

/// HWiNFO "Shared Memory Support" reader (Global\HWiNFO_SENS_SM2). Works only while HWiNFO runs with the option on
/// (free version: shared memory is limited to 12 hours, then HWiNFO must be restarted).
class HwInfo : IDisposable
{
    MemoryMappedFile map;
    DateTime nextTry = DateTime.MinValue;
    public double CpuTemp, CpuPower, GpuTemp, GpuLoad;
    public bool CpuThrottle, GpuThermal, GpuPowerLimit;
    public List<SensorValue> All = new List<SensorValue>();

    public bool Read()
    {
        CpuTemp = CpuPower = GpuTemp = GpuLoad = double.NaN;
        CpuThrottle = GpuThermal = GpuPowerLimit = false;
        if (map == null)
        {
            if (DateTime.UtcNow < nextTry) return false;
            nextTry = DateTime.UtcNow.AddSeconds(10);
            try { map = MemoryMappedFile.OpenExisting("Global\\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read); }
            catch { return false; }
        }
        try
        {
            using (var v = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
            {
                if (v.ReadUInt32(0) != 0x53695748) return Fail();          // 'HWiS'; 'DEAD' when HWiNFO is closing
                uint offS = v.ReadUInt32(20), sizeS = v.ReadUInt32(24), numS = v.ReadUInt32(28);
                uint offR = v.ReadUInt32(32), sizeR = v.ReadUInt32(36), numR = v.ReadUInt32(40);
                if (numR > 20000 || numS > 2000 || sizeR < 316) return Fail();
                var sensors = new string[numS];
                var shown = new string[numS];
                for (uint i = 0; i < numS; i++)
                {
                    sensors[i] = Str(v, offS + i * sizeS + 8, 128);
                    var user = Str(v, offS + i * sizeS + 136, 128);
                    shown[i] = "HWiNFO · " + (user != "" ? user : sensors[i]);
                }
                var all = new List<SensorValue>();
                bool cpuPkg = false;
                for (uint i = 0; i < numR; i++)
                {
                    long o = offR + i * sizeR;
                    uint type = v.ReadUInt32(o), si = v.ReadUInt32(o + 4);
                    string label = Str(v, o + 12, 128);
                    double val = v.ReadDouble(o + 284);
                    string sensor = si < numS ? sensors[si] : "";
                    bool gpuSensor = sensor.StartsWith("GPU", StringComparison.OrdinalIgnoreCase);
                    if (type != 0 && si < numS)
                    {
                        var userLabel = Str(v, o + 140, 128);
                        all.Add(new SensorValue(shown[si], userLabel != "" ? userLabel : label, val, Str(v, o + 268, 16)));
                    }
                    if (type == 1 && (label == "CPU Package" || label == "CPU (Tctl/Tdie)" || label == "CPU Die (average)"))
                    { if (!cpuPkg || label != "CPU Die (average)") CpuTemp = val; cpuPkg = true; }
                    else if (type == 1 && double.IsNaN(CpuTemp) && label == "Core Max") CpuTemp = val;
                    else if (type == 1 && label == "GPU Temperature" && gpuSensor && !(val <= GpuTemp)) GpuTemp = val;
                    else if (type == 7 && (label == "GPU Core Load" || label == "GPU Utilization") && gpuSensor && !(val <= GpuLoad)) GpuLoad = val;
                    else if (type == 4 && (label == "CPU Package Power" || label == "CPU PPT")) CpuPower = val;
                    else if (val > 0 && label.IndexOf("Thermal Throttling", StringComparison.OrdinalIgnoreCase) >= 0 && sensor.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)) CpuThrottle = true;
                    else if (val > 0 && gpuSensor && label.StartsWith("Performance Limit - Thermal", StringComparison.OrdinalIgnoreCase)) GpuThermal = true;
                    else if (val > 0 && gpuSensor && label.StartsWith("Performance Limit - Power", StringComparison.OrdinalIgnoreCase)) GpuPowerLimit = true;
                }
                All = all;
                return all.Count > 0;
            }
        }
        catch { return Fail(); }
    }

    bool Fail() { Dispose(); return false; }

    static string Str(MemoryMappedViewAccessor v, long off, int len)
    {
        var b = new byte[len];
        v.ReadArray(off, b, 0, len);
        int n = Array.IndexOf(b, (byte)0);
        return Encoding.Default.GetString(b, 0, n < 0 ? len : n).Trim();
    }

    public void Dispose() { if (map != null) { try { map.Dispose(); } catch { } map = null; } }
}

/// Windows-only sensors for the table (no driver needed): CPU threads and clocks, memory, GPU engines, disks, network, battery.
class SysSensors
{
    readonly string cpuName;
    readonly Dictionary<string, PerformanceCounter> pc = new Dictionary<string, PerformanceCounter>();
    readonly HashSet<string> activeNics = new HashSet<string>();
    DateTime refreshed = DateTime.MinValue, batteryAt = DateTime.MinValue;
    string[] disks = new string[0], nics = new string[0], cores = new string[0];
    double baseMhz = double.NaN;
    List<SensorValue> battery = new List<SensorValue>();

    public SysSensors()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
            {
                cpuName = k == null ? null : (k.GetValue("ProcessorNameString") as string);
                var mhz = k == null ? null : k.GetValue("~MHz");
                if (mhz is int) baseMhz = (int)mhz;
            }
        }
        catch { }
        cpuName = "Процессор: " + (string.IsNullOrEmpty(cpuName) ? "CPU" : System.Text.RegularExpressions.Regex.Replace(cpuName.Trim(), @"\s+", " "));
    }

    double Next(string cat, string counter, string inst)
    {
        string key = cat + "|" + counter + "|" + inst;
        PerformanceCounter c;
        try
        {
            if (!pc.TryGetValue(key, out c)) { c = new PerformanceCounter(cat, counter, inst, true); c.NextValue(); pc[key] = c; return double.NaN; }
            return c.NextValue();
        }
        catch { pc[key] = null; return double.NaN; }
    }

    static string[] Instances(string cat)
    {
        try { return new PerformanceCounterCategory(cat).GetInstanceNames(); } catch { return new string[0]; }
    }

    void Refresh()
    {
        if ((DateTime.UtcNow - refreshed).TotalSeconds < 15) return;
        refreshed = DateTime.UtcNow;
        disks = Instances("PhysicalDisk").Where(i => i != "_Total").OrderBy(i => i).ToArray();
        nics = Instances("Network Interface").Where(i => i.IndexOf("isatap", StringComparison.OrdinalIgnoreCase) < 0 && i.IndexOf("Teredo", StringComparison.OrdinalIgnoreCase) < 0).ToArray();
        cores = Instances("Processor Information").Where(i => !i.EndsWith("_Total")).OrderBy(i => i, new CoreOrder()).ToArray();
        foreach (var k in pc.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) pc.Remove(k);
    }

    class CoreOrder : IComparer<string>
    {
        public int Compare(string a, string b)
        {
            var x = a.Split(','); var y = b.Split(',');
            int r = 0;
            for (int i = 0; i < Math.Min(x.Length, y.Length) && r == 0; i++) { int p, q; r = int.TryParse(x[i], out p) && int.TryParse(y[i], out q) ? p.CompareTo(q) : string.CompareOrdinal(x[i], y[i]); }
            return r;
        }
    }

    public void Collect(List<SensorValue> L, MonSample s, CpuMeter cpu)
    {
        Refresh();
        string g = cpuName;
        L.Add(new SensorValue(g, "Загрузка общая", s.CpuLoad, "%"));
        L.Add(new SensorValue(g, "Самое загруженное ядро", s.CpuMaxCore, "%"));
        L.Add(new SensorValue(g, "Эффективная частота", s.CpuClock, "ГГц"));
        if (!double.IsNaN(s.CpuTemp)) L.Add(new SensorValue(g, "Температура", s.CpuTemp, "°C"));
        if (!double.IsNaN(s.CpuPower)) L.Add(new SensorValue(g, "Мощность пакета", s.CpuPower, "Вт"));
        L.Add(new SensorValue(g, "Троттлинг по температуре", s.CpuThermal ? 1 : 0, "да/нет"));
        for (int i = 0; i < cpu.Cores.Length; i++) L.Add(new SensorValue(g, "Поток " + i + ": загрузка", cpu.Cores[i], "%"));
        if (!double.IsNaN(baseMhz))
            for (int i = 0; i < cores.Length; i++)
                L.Add(new SensorValue(g, "Поток " + i + ": частота", Next("Processor Information", "% Processor Performance", cores[i]) / 100 * baseMhz / 1000, "ГГц"));

        g = "Память";
        double total = Benchmark.TotalRamGb();
        L.Add(new SensorValue(g, "Занято", s.RamUsed, "ГБ"));
        L.Add(new SensorValue(g, "Свободно", total - s.RamUsed, "ГБ"));
        L.Add(new SensorValue(g, "Загрузка", s.RamUsed / total * 100, "%"));
        L.Add(new SensorValue(g, "Выделено (commit)", Next("Memory", "Committed Bytes", "") / 1073741824.0, "ГБ"));
        L.Add(new SensorValue(g, "Предел выделения", Next("Memory", "Commit Limit", "") / 1073741824.0, "ГБ"));
        L.Add(new SensorValue(g, "Файл подкачки", Next("Paging File", "% Usage", "_Total"), "%"));
        L.Add(new SensorValue(g, "Ошибки страниц (с диска)", Next("Memory", "Pages Input/sec", ""), "/с"));
    }

    static readonly string[][] EngineNames =
    {
        new[] { "3D", "3D (игры)" }, new[] { "Compute", "Вычисления" }, new[] { "Copy", "Копирование" },
        new[] { "VideoDecode", "Видео: декодер" }, new[] { "VideoEncode", "Видео: кодировщик" }, new[] { "VideoProcessing", "Видео: обработка" }
    };

    public void Collect2(List<SensorValue> L, GpuEngines engines)
    {
        foreach (var e in EngineNames)
        {
            double v = double.NaN;
            foreach (var kv in engines.Types) if (kv.Key.StartsWith(e[0], StringComparison.OrdinalIgnoreCase)) v = double.IsNaN(v) ? kv.Value : Math.Max(v, kv.Value);
            if (!double.IsNaN(v)) L.Add(new SensorValue("Видеокарта: движки Windows", e[1], v, "%"));
        }

        foreach (var d in disks)
        {
            string g = "Диск " + d;
            double idle = Next("PhysicalDisk", "% Idle Time", d);
            L.Add(new SensorValue(g, "Активность", double.IsNaN(idle) ? idle : Math.Max(0, 100 - idle), "%"));
            L.Add(new SensorValue(g, "Чтение", Next("PhysicalDisk", "Disk Read Bytes/sec", d) / 1048576, "МБ/с"));
            L.Add(new SensorValue(g, "Запись", Next("PhysicalDisk", "Disk Write Bytes/sec", d) / 1048576, "МБ/с"));
            L.Add(new SensorValue(g, "Время отклика", Next("PhysicalDisk", "Avg. Disk sec/Transfer", d) * 1000, "мс"));
        }

        foreach (var n in nics)
        {
            double rx = Next("Network Interface", "Bytes Received/sec", n), tx = Next("Network Interface", "Bytes Sent/sec", n);
            if (rx > 0 || tx > 0) activeNics.Add(n);
            if (!activeNics.Contains(n)) continue;
            string g = "Сеть: " + n;
            L.Add(new SensorValue(g, "Загрузка", rx * 8 / 1e6, "Мбит/с"));
            L.Add(new SensorValue(g, "Отдача", tx * 8 / 1e6, "Мбит/с"));
        }

        if ((DateTime.UtcNow - batteryAt).TotalSeconds >= 5)
        {
            batteryAt = DateTime.UtcNow;
            battery = Battery();
        }
        L.AddRange(battery);
    }

    static List<SensorValue> Battery()
    {
        var l = new List<SensorValue>();
        try
        {
            double full = double.NaN;
            using (var q = new System.Management.ManagementObjectSearcher(@"root\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
                foreach (System.Management.ManagementObject o in q.Get()) full = Convert.ToDouble(o["FullChargedCapacity"]);
            using (var q = new System.Management.ManagementObjectSearcher(@"root\WMI", "SELECT * FROM BatteryStatus"))
                foreach (System.Management.ManagementObject o in q.Get())
                {
                    const string g = "Батарея";
                    double rem = Convert.ToDouble(o["RemainingCapacity"]), chg = Convert.ToDouble(o["ChargeRate"]), dis = Convert.ToDouble(o["DischargeRate"]);
                    if (!double.IsNaN(full) && full > 0) l.Add(new SensorValue(g, "Заряд", rem / full * 100, "%"));
                    l.Add(new SensorValue(g, "Ёмкость сейчас", rem / 1000, "Вт·ч"));
                    l.Add(new SensorValue(g, "Зарядка", chg / 1000, "Вт"));
                    l.Add(new SensorValue(g, "Расход", dis / 1000, "Вт"));
                    l.Add(new SensorValue(g, "Напряжение", Convert.ToDouble(o["Voltage"]) / 1000, "В"));
                    l.Add(new SensorValue(g, "От сети", Convert.ToBoolean(o["PowerOnline"]) ? 1 : 0, "да/нет"));
                    break;
                }
        }
        catch { }
        return l;
    }
}
