using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();

var sensorService = new HardwareSensorService();
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/scanner", () => Results.Ok(SystemScanner.GetFullScan()));
app.MapGet("/api/health", () => Results.Ok(sensorService.GetLiveHealth()));
app.MapGet("/api/smartfix", () => Results.Ok(SmartFixEngine.RunDiagnostics(sensorService.GetLiveHealth())));

app.MapPost("/api/smartfix/clean-temp", () =>
{
    var (deletedFiles, freedMb) = SmartFixEngine.CleanTempFiles();
    return Results.Ok(new { deletedFiles, freedMb });
});

app.MapPost("/api/smartfix/open-startup", () =>
{
    Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true });
    return Results.Ok();
});

app.MapGet("/api/storage", () => Results.Ok(StorageAnalyzer.Analyze()));

app.MapPost("/api/open-folder", (FolderRequest req) =>
{
    if (!string.IsNullOrWhiteSpace(req.Path) && File.Exists(req.Path))
        Process.Start("explorer.exe", $"/select,\"{req.Path}\"");
    else if (!string.IsNullOrWhiteSpace(req.Path) && Directory.Exists(req.Path))
        Process.Start("explorer.exe", $"\"{req.Path}\"");
    return Results.Ok();
});

app.MapGet("/api/games", () => Results.Ok(GameLibraryScanner.ScanGames()));

app.MapPost("/api/games/launch", (LaunchRequest req) =>
{
    if (!string.IsNullOrWhiteSpace(req.Uri))
        Process.Start(new ProcessStartInfo(req.Uri) { UseShellExecute = true });
    return Results.Ok();
});


var url = "http://localhost:5178";
app.Urls.Add(url);

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"\n  My PC est actif sur {url}");
    Console.WriteLine("  Ne ferme pas cette fenetre noire pendant que tu utilises My PC.\n");
    OpenAppWindow(url);
});

lifetime.ApplicationStopping.Register(() => sensorService.Dispose());

await app.RunAsync();

static void OpenAppWindow(string url)
{
    try
    {
        string[] edgePaths =
        [
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        ];
        var edge = edgePaths.FirstOrDefault(File.Exists);
        if (edge != null)
        {
            Process.Start(new ProcessStartInfo(edge, $"--app={url} --window-size=1280,820") { UseShellExecute = false });
            return;
        }
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
    catch { }
}

record FolderRequest(string Path);
record LaunchRequest(string Uri);

record CpuInfo(string name, int cores, int threads, int maxClockMhz);
record GpuInfo(string name, double vramGb);
record RamInfo(double totalGb, string speedMhz);
record DiskInfo(string name, string label, double totalGb, double freeGb, double usedPercent);
record FullScanResult(
    string pcName,
    string os,
    CpuInfo cpu,
    GpuInfo gpu,
    RamInfo ram,
    string motherboard,
    List<DiskInfo> disks,
    string profileSummary,
    bool isAdmin
);

static class SystemScanner
{
    public static FullScanResult GetFullScan()
    {
        string cpuName = QueryWmiFirst("Win32_Processor", "Name") ?? "Processeur inconnu";
        int cores = int.TryParse(QueryWmiFirst("Win32_Processor", "NumberOfCores"), out var c) ? c : Environment.ProcessorCount;
        int threads = int.TryParse(QueryWmiFirst("Win32_Processor", "NumberOfLogicalProcessors"), out var t) ? t : Environment.ProcessorCount;
        int maxClock = int.TryParse(QueryWmiFirst("Win32_Processor", "MaxClockSpeed"), out var m) ? m : 0;

        string gpuName = "Carte graphique standard";
        double vramGb = 0;
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController");
            foreach (ManagementObject obj in searcher.Get())
            {
                var name = obj["Name"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                gpuName = name;
                var wmiRam = obj["AdapterRAM"] != null ? Convert.ToDouble(obj["AdapterRAM"]) / (1024.0 * 1024 * 1024) : 0;
                if (wmiRam > vramGb) vramGb = Math.Round(wmiRam, 1);
                if (!name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)) break;
            }
        }
        catch { }

        var exactVram = GetExactVramFromRegistry();
        if (exactVram > vramGb) vramGb = exactVram;

        var memInfo = NativeMethods.GetMemoryInfo();
        double totalRamGb = Math.Round(memInfo.TotalPhysicalMb / 1024.0, 1);

        string ramSpeed = QueryWmiFirst("Win32_PhysicalMemory", "Speed") ?? "";
        string motherboard = $"{QueryWmiFirst("Win32_BaseBoard", "Manufacturer")} {QueryWmiFirst("Win32_BaseBoard", "Product")}".Trim();
        string osName = QueryWmiFirst("Win32_OperatingSystem", "Caption") ?? RuntimeInformation.OSDescription;

        var disks = DriveInfo.GetDrives()
            .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
            .Select(d => new DiskInfo(
                d.Name,
                string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Disque Local" : d.VolumeLabel,
                Math.Round(d.TotalSize / 1_073_741_824.0, 1),
                Math.Round(d.AvailableFreeSpace / 1_073_741_824.0, 1),
                Math.Round((1.0 - (double)d.AvailableFreeSpace / d.TotalSize) * 100, 1)
            )).ToList();

        var (cpuTier, gpuTier) = GamingChecker.EstimateTiers(cpuName, cores, gpuName, vramGb);
        string profileSummary = (cpuTier, gpuTier, totalRamGb) switch
        {
            ( >= 4, >= 4, >= 16) => "PC Performant / Gaming avancé — Idéal pour les jeux récents en 1080p/1440p Élevé, le montage vidéo et le multitâche lourd.",
            ( >= 3, >= 3, >= 16) => "PC Polyvalent / Gaming 1080p — À l'aise dans la majorité des jeux modernes (Moyen/Élevé) et très fluide en bureautique/création.",
            ( >= 2, >= 2, >= 8) => "PC Bureautique & Jeux légers — Parfait pour Internet, études, travail et jeux e-sport (Valorant, LoL, CS2, Minecraft).",
            _ => "PC Essentiel / Bureautique — Adapté à la navigation web, vidéos et bureautique. Limité pour les jeux 3D récents."
        };

        return new FullScanResult(
            Environment.MachineName,
            osName.Trim(),
            new CpuInfo(cpuName.Trim(), cores, threads, maxClock),
            new GpuInfo(gpuName.Trim(), vramGb),
            new RamInfo(totalRamGb, ramSpeed),
            string.IsNullOrWhiteSpace(motherboard) ? "Carte mère standard" : motherboard,
            disks,
            profileSummary,
            IsAdministrator()
        );
    }

    public static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string? QueryWmiFirst(string wmiClass, string prop)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT {prop} FROM {wmiClass}");
            foreach (ManagementObject obj in searcher.Get())
                return obj[prop]?.ToString();
        }
        catch { }
        return null;
    }

    private static double GetExactVramFromRegistry()
    {
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\ControlSet001\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (baseKey == null) return 0;
            double maxGb = 0;
            foreach (var sub in baseKey.GetSubKeyNames())
            {
                if (!int.TryParse(sub, out _)) continue;
                using var sk = baseKey.OpenSubKey(sub);
                var val = sk?.GetValue("HardwareInformation.qwMemorySize");
                if (val is long l && l > 0)
                    maxGb = Math.Max(maxGb, Math.Round(l / 1_073_741_824.0, 1));
                else if (val is byte[] bytes && bytes.Length >= 8)
                {
                    var u = BitConverter.ToUInt64(bytes, 0);
                    maxGb = Math.Max(maxGb, Math.Round(u / 1_073_741_824.0, 1));
                }
            }
            return maxGb;
        }
        catch { return 0; }
    }
}

sealed class HardwareSensorService : IDisposable
{
    private readonly Computer? _computer;
    private readonly UpdateVisitor _visitor = new();
    private readonly object _lock = new();
    private ulong _prevIdle, _prevKernel, _prevUser;

    public HardwareSensorService()
    {
        try
        {
            _computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true, IsStorageEnabled = true };
            _computer.Open();
        }
        catch { _computer = null; }
        NativeMethods.GetSystemTimes(out _prevIdle, out _prevKernel, out _prevUser);
    }

    public HealthSnapshot GetLiveHealth()
    {
        double cpuLoad = GetCpuUsagePercent();
        var mem = NativeMethods.GetMemoryInfo();
        double ramUsedGb = Math.Round((mem.TotalPhysicalMb - mem.AvailablePhysicalMb) / 1024.0, 1);
        double ramTotalGb = Math.Round(mem.TotalPhysicalMb / 1024.0, 1);
        double ramPercent = mem.MemoryLoadPercent;

        double? cpuTemp = null;
        double? gpuTemp = null;
        double? gpuLoad = null;

        lock (_lock)
        {
            if (_computer != null)
            {
                try
                {
                    _computer.Accept(_visitor);
                    foreach (var hw in _computer.Hardware)
                    {
                        if (hw.HardwareType == HardwareType.Cpu)
                        {
                            var tempSensor = hw.Sensors.FirstOrDefault(s =>
                                s.SensorType == SensorType.Temperature &&
                                (s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                 s.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                                 s.Name.Contains("Average", StringComparison.OrdinalIgnoreCase)))
                                ?? hw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Temperature && s.Value.HasValue);

                            if (tempSensor?.Value != null)
                                cpuTemp = Math.Round(tempSensor.Value.Value, 1);
                        }
                        else if (hw.HardwareType.ToString().StartsWith("Gpu", StringComparison.OrdinalIgnoreCase))
                        {
                            var gTemp = hw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Temperature && s.Value.HasValue);
                            if (gTemp?.Value != null)
                                gpuTemp = Math.Round(gTemp.Value.Value, 1);

                            var gLoad = hw.Sensors.FirstOrDefault(s =>
                                s.SensorType == SensorType.Load &&
                                s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) && s.Value.HasValue);
                            if (gLoad?.Value != null)
                                gpuLoad = Math.Round(gLoad.Value.Value, 1);
                        }
                    }
                }
                catch { }
            }
        }

        var topProcesses = Process.GetProcesses()
            .Select(p =>
            {
                try { return new { name = p.ProcessName, ramMb = Math.Round(p.WorkingSet64 / 1_048_576.0, 0) }; }
                catch { return null; }
            })
            .Where(x => x != null && x.ramMb > 30)
            .GroupBy(x => x!.name)
            .Select(g => new { name = g.Key, ramMb = g.Sum(x => x!.ramMb) })
            .OrderByDescending(x => x.ramMb)
            .Take(6)
            .ToList();

        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        string uptimeText = $"{(int)uptime.TotalHours}h {uptime.Minutes:D2}m";

        return new HealthSnapshot(
            cpuLoad, cpuTemp, gpuLoad, gpuTemp,
            ramUsedGb, ramTotalGb, ramPercent, uptimeText,
            SystemScanner.IsAdministrator(), topProcesses.Cast<object>().ToList()
        );
    }

    private double GetCpuUsagePercent()
    {
        if (!NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        ulong idleDiff = idle - _prevIdle;
        ulong kernelDiff = kernel - _prevKernel;
        ulong userDiff = user - _prevUser;
        _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
        ulong total = kernelDiff + userDiff;
        if (total == 0) return 0;
        return Math.Round(Math.Clamp((double)(total - idleDiff) / total * 100.0, 0, 100), 1);
    }

    public void Dispose() { try { _computer?.Close(); } catch { } }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);
        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware) sub.Accept(this);
        }
        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}

record HealthSnapshot(
    double CpuLoad, double? CpuTemp, double? GpuLoad, double? GpuTemp,
    double RamUsedGb, double RamTotalGb, double RamPercent, string Uptime,
    bool IsAdmin, List<object> TopProcesses
);

static class SmartFixEngine
{
    public static object RunDiagnostics(HealthSnapshot health)
    {
        var issues = new List<object>();

        var cDrive = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && d.Name.StartsWith("C", StringComparison.OrdinalIgnoreCase));
        if (cDrive != null)
        {
            double freePct = (double)cDrive.AvailableFreeSpace / cDrive.TotalSize * 100;
            double freeGb = Math.Round(cDrive.AvailableFreeSpace / 1_073_741_824.0, 1);
            if (freePct < 15)
            {
                issues.Add(new
                {
                    severity = freePct < 8 ? "critical" : "warning",
                    title = $"Disque principal (C:) presque plein ({freeGb} Go libres)",
                    explanation = "Quand Windows manque d'espace sur C:, les mises à jour échouent et le PC ralentit fortement.",
                    solution = "Va dans l'onglet 'Stockage' pour voir les gros fichiers inutiles ou nettoie les fichiers temporaires.",
                    actionType = "goto-storage",
                    actionLabel = "Analyser le stockage"
                });
            }
        }

        double tempMb = GetDirectorySizeMb(Path.GetTempPath());
        if (tempMb > 400)
        {
            issues.Add(new
            {
                severity = "info",
                title = $"{Math.Round(tempMb)} Mo de fichiers temporaires inutiles",
                explanation = "Les logiciels et installations laissent des fichiers temporaires qui ne servent plus à rien.",
                solution = "Tu peux les supprimer en toute sécurité (les fichiers utilisés en ce moment seront ignorés automatiquement).",
                actionType = "clean-temp",
                actionLabel = "Nettoyer maintenant"
            });
        }

        if (health.RamPercent > 82)
        {
            issues.Add(new
            {
                severity = "warning",
                title = $"Mémoire RAM très sollicitée ({health.RamPercent}%)",
                explanation = "Quand ta RAM approche de 100%, le PC se met à saccader car il manque de mémoire rapide.",
                solution = "Ferme les onglets Internet ou programmes en trop visibles dans 'PC Health'.",
                actionType = "goto-health",
                actionLabel = "Voir les apps gourmandes"
            });
        }

        if (health.CpuTemp > 85 || health.GpuTemp > 85)
        {
            issues.Add(new
            {
                severity = "critical",
                title = $"Surchauffe détectée (CPU: {health.CpuTemp?.ToString() ?? "?"}°C / GPU: {health.GpuTemp?.ToString() ?? "?"}°C)",
                explanation = "Au-dessus de 85°C, le PC réduit automatiquement sa vitesse pour se protéger, ce qui cause des ralentissements.",
                solution = "Nettoie la poussière des ventilateurs et évite de poser un PC portable sur un lit ou un coussin.",
                actionType = "none",
                actionLabel = ""
            });
        }

        int startupCount = CountStartupApps();
        if (startupCount > 8)
        {
            issues.Add(new
            {
                severity = "warning",
                title = $"{startupCount} applications se lancent toutes seules au démarrage",
                explanation = "Trop de logiciels s'ouvrent dès l'allumage du PC, ce qui le rend lent au démarrage.",
                solution = "Désactive celles dont tu n'as pas besoin tout de suite dans les paramètres Windows.",
                actionType = "open-startup",
                actionLabel = "Gérer le démarrage Windows"
            });
        }

        foreach (var crash in ReadRecentCriticalEvents())
            issues.Add(crash);

        if (issues.Count == 0)
        {
            issues.Add(new
            {
                severity = "ok",
                title = "Tout semble en pleine forme !",
                explanation = "Aucun problème grave détecté sur ton disque, ta RAM ou tes journaux Windows récents.",
                solution = "Pense simplement à faire les mises à jour Windows de temps en temps.",
                actionType = "none",
                actionLabel = ""
            });
        }

        return new { count = issues.Count, issues };
    }

    public static (int deletedFiles, double freedMb) CleanTempFiles()
    {
        int deleted = 0;
        long bytes = 0;
        var tempDir = new DirectoryInfo(Path.GetTempPath());
        foreach (var file in tempDir.EnumerateFiles("*", new System.IO.EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true }))
        {
            try { long len = file.Length; file.Delete(); deleted++; bytes += len; }
            catch { }
        }
        return (deleted, Math.Round(bytes / 1_048_576.0, 1));
    }

    private static double GetDirectorySizeMb(string path)
    {
        try
        {
            long total = 0;
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", new System.IO.EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true }))
                total += f.Length;
            return total / 1_048_576.0;
        }
        catch { return 0; }
    }

    private static int CountStartupApps()
    {
        int count = 0;
        try
        {
            using var k1 = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (k1 != null) count += k1.ValueCount;
            using var k2 = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (k2 != null) count += k2.ValueCount;
        }
        catch { }
        return count;
    }

    private static List<object> ReadRecentCriticalEvents()
    {
        var results = new List<object>();
        try
        {
            var cutoff = DateTime.Now.AddHours(-48);
            using var log = new EventLog("System");
            var entries = log.Entries.Cast<EventLogEntry>()
                .Reverse().Take(300)
                .Where(e => e.TimeGenerated >= cutoff && e.EntryType == EventLogEntryType.Error)
                .ToList();

            if (entries.Any(e => e.Source.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase) && (e.InstanceId & 0xFFFF) == 41))
            {
                results.Add(new
                {
                    severity = "critical",
                    title = "Arrêt brutal du PC détecté récemment (Kernel-Power 41)",
                    explanation = "Ton ordinateur s'est éteint ou a redémarré brutalement ces dernières 48h (coupure, écran bleu ou surchauffe).",
                    solution = "Vérifie tes températures et l'état du câble d'alimentation / de la batterie.",
                    actionType = "none",
                    actionLabel = ""
                });
            }

            if (entries.Any(e =>
                e.Source.Contains("Display", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("amdkmdag", StringComparison.OrdinalIgnoreCase)))
            {
                results.Add(new
                {
                    severity = "warning",
                    title = "Le pilote graphique a planté récemment",
                    explanation = "Ta carte graphique a eu un bug momentané (écran noir rapide ou jeu qui se ferme).",
                    solution = "Mets à jour le pilote de ta carte graphique (NVIDIA / AMD / Intel).",
                    actionType = "none",
                    actionLabel = ""
                });
            }
        }
        catch { }
        return results;
    }
}

static class StorageAnalyzer
{
    public static object Analyze()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var targets = new (string Label, string Path)[]
        {
            ("Téléchargements", Path.Combine(userProfile, "Downloads")),
            ("Vidéos", Path.Combine(userProfile, "Videos")),
            ("Documents", Path.Combine(userProfile, "Documents")),
            ("Bureau", Path.Combine(userProfile, "Desktop")),
            ("Fichiers Temporaires", Path.GetTempPath())
        };

        var categories = new List<object>();
        var allLargeFiles = new List<(string Name, string Path, long SizeBytes, DateTime LastAccess)>();
        var opts = new System.IO.EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };

        foreach (var (label, dirPath) in targets)
        {
            if (!Directory.Exists(dirPath)) continue;
            long dirTotal = 0;
            try
            {
                foreach (var fi in new DirectoryInfo(dirPath).EnumerateFiles("*", opts))
                {
                    dirTotal += fi.Length;
                    if (fi.Length > 50 * 1024 * 1024 && label != "Fichiers Temporaires")
                        allLargeFiles.Add((fi.Name, fi.FullName, fi.Length, fi.LastAccessTime));
                }
            }
            catch { }

            categories.Add(new
            {
                label, path = dirPath,
                sizeGb = Math.Round(dirTotal / 1_073_741_824.0, 2),
                sizeMb = Math.Round(dirTotal / 1_048_576.0, 0)
            });
        }

        var topFiles = allLargeFiles
            .OrderByDescending(f => f.SizeBytes).Take(15)
            .Select(f => new
            {
                name = f.Name, path = f.Path,
                sizeMb = Math.Round(f.SizeBytes / 1_048_576.0, 1),
                sizeGb = Math.Round(f.SizeBytes / 1_073_741_824.0, 2),
                lastUsed = f.LastAccess.ToString("dd/MM/yyyy")
            }).ToList();

        return new { categories, topFiles };
    }
}

static class GameLibraryScanner
{
    public static object ScanGames()
    {
        var games = new List<GameItem>();

        try
        {
            string? steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null)?.ToString();
            if (string.IsNullOrWhiteSpace(steamPath) && Directory.Exists(@"C:\Program Files (x86)\Steam"))
                steamPath = @"C:\Program Files (x86)\Steam";

            if (!string.IsNullOrWhiteSpace(steamPath) && Directory.Exists(steamPath))
            {
                var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath };
                var vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    var vdfText = File.ReadAllText(vdfPath);
                    foreach (Match m in Regex.Matches(vdfText, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        var p = m.Groups[1].Value.Replace(@"\\", @"\");
                        if (Directory.Exists(p)) libraries.Add(p);
                    }
                }

                foreach (var lib in libraries)
                {
                    var steamapps = Path.Combine(lib, "steamapps");
                    if (!Directory.Exists(steamapps)) continue;
                    foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
                    {
                        var txt = File.ReadAllText(acf);
                        var name = Regex.Match(txt, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                        var appId = Regex.Match(txt, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                        var sizeStr = Regex.Match(txt, "\"SizeOnDisk\"\\s+\"(\\d+)\"").Groups[1].Value;

                        if (string.IsNullOrWhiteSpace(name) || name.Contains("Steamworks Common", StringComparison.OrdinalIgnoreCase))
                            continue;

                        double sizeGb = long.TryParse(sizeStr, out var bytes) ? Math.Round(bytes / 1_073_741_824.0, 1) : 0;
                        games.Add(new GameItem(name, "Steam", sizeGb, $"steam://rungameid/{appId}"));
                    }
                }
            }
        }
        catch { }

        try
        {
            var epicManifestDir = @"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests";
            if (Directory.Exists(epicManifestDir))
            {
                foreach (var itemFile in Directory.EnumerateFiles(epicManifestDir, "*.item"))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(itemFile));
                    var root = doc.RootElement;
                    string? name = root.TryGetProperty("DisplayName", out var dn) ? dn.GetString() : null;
                    string? appName = root.TryGetProperty("AppName", out var an) ? an.GetString() : null;
                    long bytes = root.TryGetProperty("InstallSize", out var sz) && sz.TryGetInt64(out var v) ? v : 0;

                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(appName))
                    {
                        games.Add(new GameItem(
                            name, "Epic Games",
                            Math.Round(bytes / 1_073_741_824.0, 1),
                            $"com.epicgames.launcher://apps/{appName}?action=launch&silent=true"
                        ));
                    }
                }
            }
        }
        catch { }

        return new { count = games.Count, games = games.OrderBy(g => g.Name).ToList() };
    }

    record GameItem(string Name, string Platform, double SizeGb, string LaunchUri);
}

static class GamingChecker
{
    private sealed record GameSpec(string Title, string Genre, int MinCpu, int MinGpu, int MinRam, int RecCpu, int RecGpu, int RecRam);

    private static readonly GameSpec[] Catalog =
    [
        new("Valorant", "FPS Tactique", 1, 1, 4, 2, 2, 8),
        new("Counter-Strike 2", "FPS Tactique", 2, 2, 8, 3, 3, 16),
        new("League of Legends", "MOBA", 1, 1, 4, 2, 2, 8),
        new("Minecraft (Java)", "Sandbox", 1, 1, 4, 2, 2, 8),
        new("Fortnite", "Battle Royale", 2, 2, 8, 3, 3, 16),
        new("GTA V", "Action / Monde ouvert", 2, 2, 8, 3, 3, 8),
        new("EA Sports FC 25", "Sport", 2, 2, 8, 3, 3, 12),
        new("Call of Duty: Warzone", "Battle Royale", 3, 3, 8, 4, 4, 16),
        new("Red Dead Redemption 2", "Action / Aventure", 2, 3, 8, 3, 4, 12),
        new("Elden Ring", "Action RPG", 3, 3, 12, 4, 4, 16),
        new("Hogwarts Legacy", "Action RPG", 3, 3, 16, 4, 4, 16),
        new("Cyberpunk 2077", "RPG / Monde ouvert", 3, 3, 12, 4, 4, 16),
        new("Baldur's Gate 3", "RPG", 3, 3, 8, 4, 4, 16),
        new("Black Myth: Wukong", "Action RPG", 3, 4, 16, 4, 5, 16)
    ];

    public static object EvaluateCatalog(string? query)
    {
        var scan = SystemScanner.GetFullScan();
        string cpuName = scan.cpu.name;
        int cores = scan.cpu.cores;
        string gpuName = scan.gpu.name;
        double vramGb = scan.gpu.vramGb;
        double ramGb = scan.ram.totalGb;

        var (cpuTier, gpuTier) = EstimateTiers(cpuName, cores, gpuName, vramGb);

        var filtered = string.IsNullOrWhiteSpace(query)
            ? Catalog
            : Catalog.Where(g => g.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        var results = filtered.Select(game =>
        {
            string status, settings, fps, color;
            var notes = new List<string>();

            bool meetsMin = cpuTier >= game.MinCpu && gpuTier >= game.MinGpu && ramGb >= game.MinRam - 0.5;
            bool meetsRec = cpuTier >= game.RecCpu && gpuTier >= game.RecGpu && ramGb >= game.RecRam - 0.5;

            if (!meetsMin) { status = "Difficile / Injouable"; settings = "720p Très Faible"; fps = "< 30 FPS"; color = "red"; }
            else if (meetsRec) { status = "Fluide (Recommandé)"; settings = "1080p Élevé / Ultra"; fps = "60+ FPS"; color = "green"; }
            else { status = "Jouable (Minimum atteint)"; settings = "1080p Faible / Moyen"; fps = "35 - 55 FPS"; color = "yellow"; }

            if (gpuTier < game.RecGpu)
                notes.Add(gpuTier < game.MinGpu ? "Ta carte graphique est trop juste pour ce jeu." : "Ta carte graphique permet de jouer, mais il faudra baisser les ombres et textures.");
            if (cpuTier < game.RecCpu)
                notes.Add(cpuTier < game.MinCpu ? "Ton processeur risque de limiter fortement les performances." : "Ton processeur peut limiter les FPS dans les scènes chargées.");
            if (ramGb < game.RecRam - 0.5)
                notes.Add($"Tu as {ramGb} Go de RAM ({game.RecRam} Go recommandés) : ferme les autres apps avant de lancer le jeu.");

            if (notes.Count == 0) notes.Add("Ton PC est bien équilibré pour ce jeu !");

            return new { game.Title, game.Genre, status, settings, fps, color, explanation = string.Join(" ", notes) };
        }).ToList();

        return new { pcSummary = new { cpuName, gpuName, vramGb, ramGb, cpuTier, gpuTier }, results };
    }

    public static (int CpuTier, int GpuTier) EstimateTiers(string cpu, int cores, string gpu, double vramGb)
    {
        string c = cpu.ToUpperInvariant();
        int cpuTier = 2;
        if (c.Contains("I9") || c.Contains("RYZEN 9") || c.Contains("ULTRA 9") || cores >= 12) cpuTier = 5;
        else if (c.Contains("I7") || c.Contains("RYZEN 7") || c.Contains("ULTRA 7") || cores >= 8) cpuTier = 4;
        else if (c.Contains("I5") || c.Contains("RYZEN 5") || c.Contains("ULTRA 5") || cores >= 6) cpuTier = 3;
        else if (c.Contains("CELERON") || c.Contains("PENTIUM") || c.Contains("ATHLON") || cores <= 2) cpuTier = 1;

        string g = gpu.ToUpperInvariant();
        int gpuTier = 2;
        if (g.Contains("4090") || g.Contains("4080") || g.Contains("5080") || g.Contains("5090") || g.Contains("7900") || g.Contains("3090")) gpuTier = 5;
        else if (g.Contains("4070") || g.Contains("5070") || g.Contains("3080") || g.Contains("3070") || g.Contains("7800") || g.Contains("7700") || g.Contains("6800") || vramGb >= 10) gpuTier = 4;
        else if (g.Contains("4060") || g.Contains("5060") || g.Contains("3060") || g.Contains("2060") || g.Contains("1660") || g.Contains("6600") || g.Contains("7600") || g.Contains("ARC A7") || g.Contains("ARC B5") || vramGb >= 6) gpuTier = 3;
        else if (g.Contains("UHD") || g.Contains("HD GRAPHICS") || g.Contains("VEGA") || g.Contains("RADEON(TM) GRAPHICS") || g.Contains("IRIS") || vramGb <= 2) gpuTier = 1;

        return (cpuTier, gpuTier);
    }
}

static class NativeMethods
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength; public uint dwMemoryLoad;
        public ulong ullTotalPhys; public ulong ullAvailPhys;
        public ulong ullTotalPageFile; public ulong ullAvailPageFile;
        public ulong ullTotalVirtual; public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);

    public static (double TotalPhysicalMb, double AvailablePhysicalMb, double MemoryLoadPercent) GetMemoryInfo()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
            return (mem.ullTotalPhys / 1_048_576.0, mem.ullAvailPhys / 1_048_576.0, mem.dwMemoryLoad);
        return (0, 0, 0);
    }
}