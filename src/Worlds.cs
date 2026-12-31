// Lists, creates, renames, moves and deletes worlds.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;

namespace SevenDaysManager
{
    public class WorldItem
    {
        public string Name { get; set; }
        public string Size { get; set; }
        public string Seed { get; set; }
        public string Kind { get { return Generated ? "Generated" : "Built in"; } }
        public int Blocks;
        public string Saves { get { return SaveNames.Count == 0 ? "None" : string.Join(", ", SaveNames); } }
        public string Made { get; set; }
        public string Disk { get; set; }
        public string InUse { get { return Current ? "Yes" : ""; } }
        public bool Generated, Current;
        public string Path;
        public List<string> SaveNames = new List<string>();
    }

    public static class Worlds
    {
        // The world the server is set to use. For random worlds the config only says "RWG"; the log has the name.
        public static string Current(string cfgWorld, LogInfo log)
        {
            return cfgWorld == "RWG" || cfgWorld == "" ? log.World ?? "" : cfgWorld;
        }

        public static List<WorldItem> List(string serverDir, string userData, string current)
        {
            var r = new List<WorldItem>();
            string own = userData == null ? null : Path.Combine(userData, "GeneratedWorlds");
            foreach (WorldFolder f in WorldMap.Find(serverDir, userData))
            {
                var w = new WorldItem { Name = f.Name, Path = f.Path, Current = f.Name.Equals(current, StringComparison.OrdinalIgnoreCase) };
                w.Generated = own != null && Path.GetDirectoryName(f.Path).Equals(own, StringComparison.OrdinalIgnoreCase);
                int n = (int)Math.Round(Math.Sqrt(new FileInfo(Path.Combine(f.Path, "dtm.raw")).Length / 2.0));
                w.Blocks = n; w.Size = n + " x " + n; w.Seed = w.Generated ? SeedOf(f.Path) : "";
                w.Made = w.Generated ? Directory.GetCreationTime(f.Path).ToString("yyyy-MM-dd HH:mm") : "";
                if (w.Generated) w.Disk = (new DirectoryInfo(f.Path).GetFiles("*", SearchOption.AllDirectories).Sum(x => x.Length) / 1048576) + " MB";
                w.SaveNames = SaveNames(userData, f.Name);
                r.Add(w);
            }
            return r.OrderByDescending(w => w.Current).ThenByDescending(w => w.Generated).ThenBy(w => w.Name).ToList();
        }

        // The game notes the seed in map_info.xml. Empty if it is missing.
        static string SeedOf(string dir)
        {
            try
            {
                var x = new XmlDocument();
                x.Load(Path.Combine(dir, "map_info.xml"));
                var e = x.SelectSingleNode("//property[@class='Generation']/property[@name='Seed']") as XmlElement;
                return e == null ? "" : e.GetAttribute("value");
            }
            catch (Exception) { return ""; }
        }

        public static List<string> SaveNames(string userData, string world)
        {
            string d = userData == null ? null : Path.Combine(userData, "Saves", world);
            return d != null && Directory.Exists(d) ? Directory.GetDirectories(d).Select(Path.GetFileName).ToList() : new List<string>();
        }

        // Points the server at a world. Takes effect at its next start.
        public static void Apply(GameServer s, string world, string game, string backupRoot)
        {
            CheckName(game, "saved game name");
            s.BackupConfigs(backupRoot);
            var ch = new Dictionary<string, string>();
            ch["GameWorld"] = world; ch["GameName"] = game.Trim();
            s.Config.Save(ch);
        }

        public static void CheckName(string name, string what)
        {
            if (!Regex.IsMatch(name.Trim(), "^[A-Za-z0-9_\\-. ]{1,60}$") || name.Trim().EndsWith(".") || name.Trim().StartsWith(".")
                || Regex.IsMatch(name.Trim(), "^(con|prn|aux|nul|com\\d|lpt\\d|rwg)(\\..*)?$", RegexOptions.IgnoreCase))
                throw new UserError("Pick a different " + what + ". Use letters, numbers, spaces, dots, dashes and underscores.");
        }

        static void CheckOwn(WorldItem w, string what)
        {
            if (!w.Generated) throw new UserError("Worlds that come with the game or a mod cannot be " + what + ".");
        }
        static string Target(string userData, string name)
        {
            string d = Path.Combine(userData, "GeneratedWorlds", name);
            if (Directory.Exists(d)) throw new UserError("There is already a world named " + name + ".");
            return d;
        }

        // Renames the world and its saved games together, and the server's setting if it uses this world.
        public static void Rename(GameServer s, string userData, WorldItem w, string name, string backupRoot)
        {
            CheckOwn(w, "renamed");
            name = name.Trim();
            CheckName(name, "world name");
            s.RequireStopped("rename a world");
            string to = Target(userData, name), saves = Path.Combine(userData, "Saves", w.Name), savesTo = Path.Combine(userData, "Saves", name);
            if (Directory.Exists(savesTo)) throw new UserError("There are already saved games for a world named " + name + ".");
            Directory.Move(w.Path, to);
            try { if (Directory.Exists(saves)) Directory.Move(saves, savesTo); }
            catch (Exception) { Directory.Move(to, w.Path); throw; }
            if (w.Current) Apply(s, name, s.Config.Get("GameName"), backupRoot);
        }

        // 'open' is the world a running server has loaded, which can differ from the one it is set to use next.
        public static void Delete(GameServer s, string userData, WorldItem w, bool savesToo, string open, IntPtr owner)
        {
            CheckOwn(w, "deleted");
            if (w.Current) throw new UserError("The server is set to use this world. Switch it to another one first.");
            if (w.Name.Equals(open, StringComparison.OrdinalIgnoreCase)) throw new UserError("The server has this world open. Restart it on the other world first.");
            s.RequireLocal();
            RecycleBin.Send(w.Path, owner);
            string saves = Path.Combine(userData, "Saves", w.Name);
            if (savesToo && Directory.Exists(saves)) RecycleBin.Send(saves, owner);
        }

        public static void Export(WorldItem w, string zip)
        {
            string part = zip + ".partial";
            try
            {
                using (var fs = new FileStream(part, FileMode.Create))
                using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
                    foreach (string f in Directory.GetFiles(w.Path, "*", SearchOption.AllDirectories))
                        using (var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (Stream dst = z.CreateEntry(w.Name + "/" + f.Substring(w.Path.Length + 1).Replace('\\', '/'), CompressionLevel.Fastest).Open()) src.CopyTo(dst);
                if (File.Exists(zip)) File.Delete(zip); // the save dialog already asked about replacing it
                File.Move(part, zip);
            }
            finally { if (File.Exists(part)) File.Delete(part); }
        }

        public static string Import(GameServer s, string userData, string zip)
        {
            s.RequireLocal();
            string tmp = Path.Combine(userData, "world-import-" + Guid.NewGuid().ToString("N"));
            try
            {
                Zips.Extract(zip, tmp, "");
                var found = Directory.GetFiles(tmp, "dtm.raw", SearchOption.AllDirectories).Select(Path.GetDirectoryName)
                    .Where(d => File.Exists(Path.Combine(d, "biomes.png")) && File.Exists(Path.Combine(d, "prefabs.xml"))).ToList();
                if (found.Count == 0) throw new UserError("That zip does not contain a 7 Days to Die world.");
                if (found.Count > 1) throw new UserError("That zip contains more than one world. Import them one at a time.");
                string name = found[0] == tmp ? Path.GetFileNameWithoutExtension(zip) : Path.GetFileName(found[0]);
                CheckName(name, "name for the world's folder in the zip");
                string to = Target(userData, name);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                Directory.Move(found[0], to);
                return name;
            }
            finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); }
        }
    }

    static class RecycleBin
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Op
        {
            public IntPtr hwnd; public uint func; public string from; public string to; public ushort flags;
            [MarshalAs(UnmanagedType.Bool)] public bool aborted; public IntPtr names; public string title;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref Op op);

        public static void Send(string folder, IntPtr owner)
        {
            // Undoable, no "are you sure" (the app asked), but still warn if it is too big for the Recycle Bin.
            var op = new Op { hwnd = owner, func = 3, from = folder + "\0\0", flags = 0x40 | 0x10 | 0x4000 };
            int r = SHFileOperation(ref op);
            if (op.aborted) throw new UserError("Cancelled. Nothing more was deleted.");
            if (r != 0 || Directory.Exists(folder)) throw new UserError("Windows could not delete " + folder + ". Something may be using it.");
        }
    }

    // Builds a world with a second, temporary copy of the server program that has its own ports, settings and
    // data folder. The real server can keep running. The game has no other way to generate a world.
    public class WorldMaker
    {
        public static readonly int[] Sizes = { 6144, 8192, 10240 };

        public static string RandomSeed()
        {
            const string c = "abcdefghjkmnpqrstuvwxyz23456789";
            var r = new Random();
            return new string(Enumerable.Range(0, 10).Select(i => c[r.Next(c.Length)]).ToArray());
        }

        // Returns the new world's name. 'name' may be empty to keep the one the game makes up.
        public static string Make(GameServer s, string userData, string seed, int size, string name, Action<string> progress, CancellationToken cancel)
        {
            s.RequireLocal();
            seed = seed.Trim(); name = name.Trim();
            if (seed == "" || seed.Length > 60) throw new UserError("Enter a seed of up to 60 characters.");
            if (!Sizes.Contains(size)) throw new UserError("Pick one of the listed sizes.");
            string own = Path.Combine(userData, "GeneratedWorlds");
            if (name != "") { Worlds.CheckName(name, "world name"); if (Directory.Exists(Path.Combine(own, name))) throw new UserError("There is already a world named " + name + "."); }
            WorldItem same = Worlds.List(s.Dir, userData, "").FirstOrDefault(w => w.Generated && w.Blocks == size && w.Seed == seed);
            if (same != null) throw new UserError("You already have this world: " + same.Name + ". The same seed and size always make the same world.");
            Directory.CreateDirectory(userData);
            // On the same drive as the worlds, so the finished one can simply be moved into place.
            string work = Path.Combine(userData, "world-maker-" + Guid.NewGuid().ToString("N").Substring(0, 8)), data = Path.Combine(work, "data"), log = Path.Combine(work, "log.txt");
            Directory.CreateDirectory(data);
            Process p = null;
            IntPtr job = IntPtr.Zero;
            try
            {
                string cfg = Path.Combine(work, "serverconfig.xml");
                WriteConfig(s, cfg, data, seed, size);
                var si = new ProcessStartInfo(Path.Combine(s.Dir, GameServer.ExeName + ".exe"),
                    "-logfile \"" + log + "\" -quit -batchmode -nographics -configfile=\"" + cfg + "\" -crossplatform=None -serverplatforms=Steam,LAN -dedicated");
                si.WorkingDirectory = s.Dir;
                si.UseShellExecute = false;
                si.EnvironmentVariables["SteamAppId"] = "251570";
                si.EnvironmentVariables["SteamGameId"] = "251570";
                p = GameServer.StartBuilder(si);
                job = KillWithApp(p);
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
                Wait(p, log, progress, cancel);
                Stop(p);
                string made = Directory.Exists(Path.Combine(data, "GeneratedWorlds")) ? Directory.GetDirectories(Path.Combine(data, "GeneratedWorlds")).FirstOrDefault(d => File.Exists(Path.Combine(d, "dtm.raw"))) : null;
                if (made == null) throw new UserError("The game finished without making a world.");
                if (name == "") name = Path.GetFileName(made);
                string to = Path.Combine(own, name);
                if (Directory.Exists(to)) throw new UserError("You already have this world: " + name + ". The same seed and size always make the same world.");
                Directory.CreateDirectory(own);
                Directory.Move(made, to);
                return name;
            }
            finally
            {
                if (p != null) { Stop(p); GameServer.ForgetBuilder(p.Id); p.Dispose(); }
                if (job != IntPtr.Zero) CloseHandle(job);
                Clean(work);
            }
        }

        static void Clean(string work)
        {
            for (int i = 0; i < 20 && Directory.Exists(work); i++)
                try { Directory.Delete(work, true); } catch (Exception) { Thread.Sleep(250); }
        }

        // Removes folders left behind if the PC lost power while making a world.
        public static void CleanLeftovers(string userData)
        {
            if (!Directory.Exists(userData)) return;
            foreach (string d in Directory.GetDirectories(userData, "world-maker-????????"))
                if (Directory.GetLastWriteTime(d) < DateTime.Now.AddDays(-1)) try { Directory.Delete(d, true); } catch (Exception) { }
        }

        static void Stop(Process p)
        {
            try { if (!p.HasExited) p.Kill(); p.WaitForExit(15000); } catch (Exception) { }
        }

        static void Wait(Process p, string log, Action<string> progress, CancellationToken cancel)
        {
            var info = new LogInfo();
            long pos = 0;
            DateTime end = DateTime.Now.AddMinutes(60);
            progress("Starting the world builder");
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                bool gone = p.HasExited;
                if (File.Exists(log))
                {
                    string t = Logs.ReadFrom(log, ref pos, 64 * 1024 * 1024);
                    Logs.Scan(t, info);
                    string step = null;
                    foreach (Match m in Regex.Matches(t, "WorldGenerator:.*?\\d+:\\d\\d: ([^\\r\\n]+)")) step = m.Groups[1].Value;
                    if (t.Contains("RWG SaveData in")) step = "Saving the world";
                    if (step != null) progress(step);
                    if (Finished(t)) return;
                }
                if (gone) throw new UserError("The world builder closed early." + (info.LastError == null ? "" : " It said: " + info.LastError));
                if (DateTime.Now > end) throw new UserError("Gave up after an hour without a finished world.");
                cancel.WaitHandle.WaitOne(500);
            }
        }
        static bool Finished(string t) { return t.Contains(" INF StartGame done"); }

        static void WriteConfig(GameServer s, string path, string data, string seed, int size)
        {
            File.Copy(s.ConfigPath, path);
            var c = new ServerConfig(path);
            var have = new HashSet<string>(c.Load().Select(i => i.Name));
            int port = FreePort();
            var want = new Dictionary<string, string> {
                { "GameWorld", "RWG" }, { "WorldGenSeed", seed }, { "WorldGenSize", size.ToString() }, { "GameName", "WorldMaker" },
                { "ServerName", "World builder" }, { "ServerPort", port.ToString() }, { "ServerVisibility", "0" }, { "ServerPassword", Guid.NewGuid().ToString("N") },
                { "ServerMaxPlayerCount", "1" }, { "ServerAllowCrossplay", "false" }, { "EACEnabled", "false" }, { "TelnetEnabled", "false" }, { "WebDashboardEnabled", "false" },
                { "EnableMapRendering", "false" }, { "TerminalWindowEnabled", "false" }, { "UserDataFolder", data } };
            c.Save(want.Where(x => have.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value));
            if (have.Contains("UserDataFolder")) return;
            bool bom;
            string t = TextFile.Read(path, out bom);
            int at = t.LastIndexOf("</ServerSettings>", StringComparison.Ordinal);
            if (at < 0) throw new UserError("serverconfig.xml is not in the expected format.");
            t = t.Insert(at, "<property name=\"UserDataFolder\" value=\"" + data.Replace("&", "&amp;").Replace("'", "&apos;") + "\"/>\r\n");
            new XmlDocument().LoadXml(t);
            TextFile.Write(path, t, bom);
        }

        // The game uses the port and the few after it, over both TCP and UDP.
        static int FreePort()
        {
            IPGlobalProperties g = IPGlobalProperties.GetIPGlobalProperties();
            var used = new HashSet<int>(g.GetActiveUdpListeners().Concat(g.GetActiveTcpListeners()).Select(e => e.Port));
            for (int p = 27100; p < 28000; p += 10) if (!Enumerable.Range(p, 5).Any(used.Contains)) return p;
            throw new UserError("Could not find a free network port for the world builder.");
        }

        // Measured with V3.5.0: 3 GB for the smallest size and 4.8 GB for the largest.
        public static int MemoryNeededGb(int size) { return size <= 6144 ? 4 : size <= 8192 ? 5 : 6; }

        public static double FreeMemoryGb()
        {
            var m = new MemoryStatus { length = 64 };
            return GlobalMemoryStatusEx(ref m) ? m.availPhys / 1073741824.0 : 99;
        }

        // Ties the builder to this app, so it can never be left running on its own.
        static IntPtr KillWithApp(Process p)
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            var info = new JobLimits();
            info.flags = 0x2000;
            int n = Marshal.SizeOf(typeof(JobLimits));
            if (!SetInformationJobObject(job, 9, ref info, n) || !AssignProcessToJobObject(job, p.Handle)) { CloseHandle(job); return IntPtr.Zero; }
            return job;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct JobLimits
        {
            public long perProcess, perJob; public uint flags; public UIntPtr minSet, maxSet; public uint active; public UIntPtr affinity; public uint priority, sched;
            public ulong io1, io2, io3, io4, io5, io6; public UIntPtr procMem, jobMem, peakProc, peakJob;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct MemoryStatus { public uint length, load; public ulong totalPhys, availPhys, totalPage, availPage, totalVirt, availVirt, ext; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobLimits info, int size);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus m);
    }
}
