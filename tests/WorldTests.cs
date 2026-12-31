// WorldTests.exe test <server folder> <work>                          checks world management with the fake server
// WorldTests.exe real <server folder> <data folder> <seed> <size>     makes a world with the real game, then renames it and
//                                                                     starts the real server on it
// WorldTests.exe admins <server folder> <data folder>                checks adding admins with the real game
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using SevenDaysManager;

static class WorldTests
{
    static int failed, passed;
    static void Check(string name, bool ok) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); }
    static string Error(Action a) { try { a(); return null; } catch (UserError e) { return e.Message; } }
    static bool Wait(Func<bool> f, int s) { for (int i = 0; i < s * 5; i++) { if (f()) return true; Thread.Sleep(200); } return false; }
    static bool Up(GameServer s) { using (var p = s.FindProcess()) return p != null; }
    static bool NoLeftovers(string ud) { return Directory.GetDirectories(ud, "world-*").Length == 0; }

    static void Test(string server, string work)
    {
        var s = new GameServer(server);
        string ud = Path.Combine(server, "userdata"), own = Path.Combine(ud, "GeneratedWorlds"), backups = Path.Combine(work, "wb");
        byte[] before = File.ReadAllBytes(s.ConfigPath);
        var steps = new List<string>();
        string made = WorldMaker.Make(s, ud, "seed & <1>", 6144, "", p => steps.Add(p), CancellationToken.None);
        Check("make: world lands in GeneratedWorlds", made == "Fake Valley" && File.Exists(Path.Combine(own, made, "dtm.raw")));
        Check("make: seed with special characters reaches the game", Worlds.List(server, ud, "").Single(w => w.Name == made).Seed == "seed & <1>");
        Check("make: reports progress", steps.Contains("Fake step") && steps.Contains("Saving the world"));
        Check("make: server settings untouched", before.SequenceEqual(File.ReadAllBytes(s.ConfigPath)));
        Check("make: cleans up", NoLeftovers(ud) && Process.GetProcessesByName("7DaysToDieServer").All(p => { try { return !p.MainModule.FileName.StartsWith(server); } catch (Exception) { return true; } }));
        Check("make: same world twice is refused", (Error(() => WorldMaker.Make(s, ud, "x", 6144, "", p => { }, CancellationToken.None)) ?? "").Contains("already have") && NoLeftovers(ud));
        Check("make: a seed already used is refused at once", (Error(() => WorldMaker.Make(s, ud, "seed & <1>", 6144, "Other", p => { throw new Exception("started"); }, CancellationToken.None)) ?? "").Contains("already have"));
        Check("make: bad name refused", Error(() => WorldMaker.Make(s, ud, "x", 6144, "../up", p => { }, CancellationToken.None)) != null);
        Check("make: unlisted size refused", Error(() => WorldMaker.Make(s, ud, "x", 5000, "", p => { }, CancellationToken.None)) != null);
        Check("make: failure is reported", (Error(() => WorldMaker.Make(s, ud, "fail", 6144, "Broken", p => { }, CancellationToken.None)) ?? "").Contains("fake problem") && NoLeftovers(ud) && !Directory.Exists(Path.Combine(own, "Broken")));
        var c = new CancellationTokenSource();
        bool stopped = false, hidden = false;
        try { WorldMaker.Make(s, ud, "slow", 6144, "Slow", p => { if (p == "Fake step") { hidden = !Up(s); c.Cancel(); } }, c.Token); } catch (OperationCanceledException) { stopped = true; }
        Check("make: cancel stops it and leaves nothing", stopped && NoLeftovers(ud) && !Directory.Exists(Path.Combine(own, "Slow")));
        Check("make: the builder is not mistaken for the server", hidden);

        s.Start();
        Wait(() => Up(s), 5);
        WorldMaker.Make(s, ud, "y", 6144, "Second One", p => { }, CancellationToken.None);
        Check("make: works while the server runs, and leaves it running", Directory.Exists(Path.Combine(own, "Second One")) && Up(s));
        Func<string, WorldItem> get = n => Worlds.List(server, ud, Worlds.Current(s.Config.Get("GameWorld"), new LogInfo())).FirstOrDefault(w => w.Name == n);
        Check("list: shows each world", get("Fake Valley").Generated && !get("Navezgane").Generated && get("Navezgane").Current && get("Navezgane").Saves == "MyGame");
        Check("rename: refused while running", Error(() => Worlds.Rename(s, ud, get("Second One"), "Other", backups)) != null);
        Check("delete: refuses the world the server has open", Error(() => Worlds.Delete(s, ud, get("Second One"), false, "Second One", IntPtr.Zero)) != null && get("Second One") != null);
        using (var p = s.FindProcess()) { p.Kill(); p.WaitForExit(); }

        Worlds.Apply(s, "Fake Valley", "Season 2", backups);
        Check("use: writes the config", s.Config.Get("GameWorld") == "Fake Valley" && s.Config.Get("GameName") == "Season 2" && get("Fake Valley").Current);
        Check("use: bad save name refused", Error(() => Worlds.Apply(s, "Fake Valley", "a/b", backups)) != null && s.Config.Get("GameName") == "Season 2");
        Check("use: config backed up first", Directory.GetFiles(backups, "serverconfig.xml", SearchOption.AllDirectories).Any(f => before.SequenceEqual(File.ReadAllBytes(f))));
        Directory.CreateDirectory(Path.Combine(ud, "Saves", "Fake Valley", "Season 2"));
        Worlds.Rename(s, ud, get("Fake Valley"), "Hope County", backups);
        Check("rename: moves world, saves and config together", get("Fake Valley") == null && get("Hope County").Current && get("Hope County").Saves == "Season 2" && s.Config.Get("GameName") == "Season 2");
        Check("rename: taken name refused", Error(() => Worlds.Rename(s, ud, get("Hope County"), "Second One", backups)) != null);
        Check("rename: built-in refused", Error(() => Worlds.Rename(s, ud, get("Navezgane"), "Nav", backups)) != null);

        string zip = Path.Combine(work, "world.zip");
        Worlds.Export(get("Second One"), zip);
        Check("import: existing world not overwritten", Error(() => Worlds.Import(s, ud, zip)) != null && NoLeftovers(ud));
        Check("delete: refuses the world in use", Error(() => Worlds.Delete(s, ud, get("Hope County"), true, null, IntPtr.Zero)) != null && get("Hope County") != null);
        Check("delete: refuses built-in worlds", Error(() => Worlds.Delete(s, ud, get("Navezgane"), true, null, IntPtr.Zero)) != null && get("Navezgane") != null);
        Directory.CreateDirectory(Path.Combine(ud, "Saves", "Second One", "Keep"));
        Worlds.Delete(s, ud, get("Second One"), false, null, IntPtr.Zero);
        Check("delete: removes the world, keeps saves unless asked", get("Second One") == null && Directory.Exists(Path.Combine(ud, "Saves", "Second One", "Keep")));
        Check("import: brings an exported world back", Worlds.Import(s, ud, zip) == "Second One" && File.Exists(Path.Combine(own, "Second One", "dtm.raw")) && NoLeftovers(ud));
        Worlds.Delete(s, ud, get("Second One"), true, null, IntPtr.Zero);
        Check("delete: takes saves too when asked", !Directory.Exists(Path.Combine(ud, "Saves", "Second One")));
        string bad = Path.Combine(work, "notworld.zip");
        using (var z = ZipFile.Open(bad, ZipArchiveMode.Create)) z.CreateEntry("readme.txt");
        Check("import: other zips refused", Error(() => Worlds.Import(s, ud, bad)) != null && NoLeftovers(ud));
    }

    static void Real(string server, string ud, string seed, int size)
    {
        var s = new GameServer(server);
        var w = Stopwatch.StartNew();
        string last = "";
        string made = WorldMaker.Make(s, ud, seed, size, "", p => { if (p != last) Console.WriteLine((int)w.Elapsed.TotalSeconds + "s  " + (last = p)); }, CancellationToken.None);
        Console.WriteLine((int)w.Elapsed.TotalSeconds + "s  made " + made);
        string dir = Path.Combine(ud, "GeneratedWorlds", made);
        Console.WriteLine(string.Join(", ", new DirectoryInfo(dir).GetFiles().Select(f => f.Name + " " + f.Length)));
        Check("real: nothing left behind", NoLeftovers(ud) && !Up(s));
        WorldMap m = WorldMap.Load(dir, server, ud);
        Check("real: the map can draw it", m.Size == size && m.Pois.Count > 100);

        // Use it under a new name and see whether the real server loads it rather than making another.
        WorldItem item = Worlds.List(server, ud, "").Single(x => x.Name == made);
        Worlds.Rename(s, ud, item, "Renamed Test", Path.Combine(ud, "backups"));
        Worlds.Apply(s, "Renamed Test", "Season 2", Path.Combine(ud, "backups"));
        string log = s.Start();
        var info = new LogInfo();
        long pos = 0;
        bool up = Wait(() => { if (File.Exists(log)) Logs.Scan(Logs.ReadFrom(log, ref pos, 1 << 26), info); return info.Ready || !Up(s); }, 200) && info.Ready;
        Check("real: server starts on the renamed world", up && info.World == "Renamed Test");
        if (!up) Console.WriteLine("last error: " + info.LastError);
        if (up) Telnet(s);
        using (var p = s.FindProcess()) if (p != null) { p.Kill(); p.WaitForExit(); }
        Check("real: saved under the new names", Directory.Exists(Path.Combine(ud, "Saves", "Renamed Test", "Season 2")));
        Check("real: no second world was generated", Directory.GetDirectories(Path.Combine(ud, "GeneratedWorlds")).Length == 1);
    }

    // Adds and removes admins on the real game, both by command and by editing its file.
    static void Admins(string server, string ud)
    {
        var s = new GameServer(server);
        string file = Path.Combine(ud, "Saves", "serveradmin.xml"), one = "Steam_76561198000000005", two = "Steam_76561198000000006";
        Func<string, AccessEntry> get = id => AccessEntry.Load(file).FirstOrDefault(a => a.Kind == "Admin" && a.Id == id);
        using (TelnetClient t = Boot(s))
        {
            Check("real admins: the game made its file", File.Exists(file));
            t.Send("admin add " + one + " 0 \"Nova Test\"");
            Check("real admins: command adds one", Wait(() => get(one) != null && get(one).Name == "Nova Test" && get(one).Level == "0", 10));
            t.Send("admin add " + one + " 3 \"Nova Test\"");
            Check("real admins: command changes the level", Wait(() => get(one).Level == "3", 10));
            t.Send("admin remove " + one);
            Check("real admins: command removes one", Wait(() => get(one) == null, 10));
            t.Send("shutdown");
            Wait(() => !Up(s), 60);
        }
        string before = File.ReadAllText(file);
        AdminList.Add(file, two, "File Test", 0);
        AdminList.Add(file, one, "", 7);
        AdminList.Remove(file, one);
        using (TelnetClient t = Boot(s))
        {
            var said = new List<string>();
            t.Line += l => { lock (said) said.Add(l); };
            t.Send("admin list");
            bool heard = Wait(() => { lock (said) return said.Any(l => l.Contains("76561198000000006")); }, 10);
            lock (said) foreach (string l in said.Where(l => !TelnetClient.IsLogLine(l)).Take(8)) Console.WriteLine("  said: " + l);
            Check("real admins: the game accepts the edited file", heard && !said.Any(l => l.Contains("76561198000000005")));
            t.Send("shutdown");
            Wait(() => !Up(s), 60);
        }
        AdminList.Remove(file, two);
        Check("real admins: undoing the edits restores the file", File.ReadAllText(file) == before);
    }

    static TelnetClient Boot(GameServer s)
    {
        string log = s.Start();
        var info = new LogInfo();
        long pos = 0;
        if (!Wait(() => { if (File.Exists(log)) Logs.Scan(Logs.ReadFrom(log, ref pos, 1 << 26), info); return info.Ready; }, 150)) throw new Exception("server did not start: " + info.LastError);
        var t = new TelnetClient();
        t.Connect(int.Parse(s.Config.Get("TelnetPort")), s.Config.Get("TelnetPassword"));
        return t;
    }

    // The same commands the app uses, against the real game.
    static void Telnet(GameServer s)
    {
        using (var t = new TelnetClient())
        {
            var other = new List<string>();
            t.Line += l => { lock (other) other.Add(l); };
            t.Connect(int.Parse(s.Config.Get("TelnetPort")), s.Config.Get("TelnetPassword"));
            Check("real: player list answers", t.Query("lp", Player.ListEnd, 5000) != null);
            List<string> le = t.Query("le", Player.ListEnd, 5000), time = t.Query("gettime", new System.Text.RegularExpressions.Regex("^Day \\d+,"), 5000);
            Check("real: entity list answers", le != null);
            Check("real: game time answers: " + (time == null ? "" : time.Last()), time != null);
            t.Send("saveworld");
            t.Send("shutdown");
            Check("real: saves and shuts down on command", Wait(() => !Up(s), 60));
            lock (other) foreach (string l in other.Where(l => !TelnetClient.IsLogLine(l) && l.Trim() != "").Take(6)) Console.WriteLine("  said: " + l);
        }
    }

    [STAThread]
    static int Main(string[] a)
    {
        if (a[0] == "real") Real(a[1], a[2], a[3], int.Parse(a[4])); else if (a[0] == "admins") Admins(a[1], a[2]); else Test(a[1], a[2]);
        Console.WriteLine(passed + " passed, " + failed + " failed");
        return failed == 0 ? 0 : 1;
    }
}
