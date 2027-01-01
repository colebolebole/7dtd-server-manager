// Usage: CoreTests.exe <server folder holding the fake server> <work folder>
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using SevenDaysManager;

static class CoreTests
{
    static int failed, passed;
    static void Check(string name, bool ok) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); }
    static bool Throws(Action a) { try { a(); return false; } catch (UserError) { return true; } }
    static bool Wait(Func<bool> f, int s) { for (int i = 0; i < s * 10; i++) { if (f()) return true; Thread.Sleep(100); } return false; }
    static bool Up(GameServer s) { using (var p = s.FindProcess()) return p != null; }

    static int Main(string[] a)
    {
        var s = new GameServer(a[0]);
        string work = a[1], root = Path.Combine(work, "backups"), data = Path.Combine(a[0], "userdata");

        // config
        byte[] before = File.ReadAllBytes(s.ConfigPath);
        var items = s.Config.Load();
        Check("config: reads settings", items.Count > 50 && s.Config.Get("ServerPort") == "26900");
        Check("config: skips commented-out UserDataFolder", items.All(i => i.Name != "UserDataFolder"));
        Check("config: reads descriptions", items.First(i => i.Name == "ServerPort").Description.StartsWith("Port you want"));
        var ch = new Dictionary<string, string>();
        ch["ServerPassword"] = "a\"b<c>&d'$1"; ch["ServerName"] = "Caf\u00e9";
        s.Config.Save(ch);
        Check("config: special characters round-trip", s.Config.Get("ServerPassword") == ch["ServerPassword"] && s.Config.Get("ServerName") == ch["ServerName"]);
        ch["ServerPassword"] = ""; ch["ServerName"] = items.First(i => i.Name == "ServerName").Value;
        s.Config.Save(ch);
        Check("config: undoing edits gives identical bytes", before.SequenceEqual(File.ReadAllBytes(s.ConfigPath)));
        ch.Clear(); ch["Nope"] = "1";
        Check("config: unknown setting refused", Throws(() => s.Config.Save(ch)));
        Check("config: bad port refused", ServerConfig.Validate("ServerPort", "26900", "99999") != null && ServerConfig.Validate("ServerPort", "26900", "x") != null);
        Check("config: text password after numeric one allowed", ServerConfig.Validate("ServerPassword", "1234", "abc") == null);

        // Epic switch
        byte[] plat = File.ReadAllBytes(s.PlatformPath);
        s.SetEpic(true, root);
        Check("epic: on", s.EpicOn() && s.Config.Get("EACEnabled") == "true" && File.ReadAllText(s.PlatformPath).Contains("serverplatforms=Steam,XBL,PSN,LAN,"));
        string snap = s.BackupConfigs(root);
        s.SetEpic(false, root);
        Check("epic: off", !s.EpicOn() && s.Config.Get("EACEnabled") == "false" && plat.SequenceEqual(File.ReadAllBytes(s.PlatformPath)));
        Check("update: puts settings back", s.RestoreConfigValues(snap) == 1 && s.EpicOn());
        s.SetEpic(false, root);

        // mods
        var mod = s.Mods().First();
        s.SetModEnabled(mod, false);
        Check("mods: off", !s.Mods().First(m => m.Folder == mod.Folder).Enabled && !Directory.Exists(Path.Combine(s.ModsDir, mod.Folder)));
        s.SetModEnabled(s.Mods().First(m => m.Folder == mod.Folder), true);
        Check("mods: on again", s.Mods().First(m => m.Folder == mod.Folder).Enabled);
        string zip = Path.Combine(work, "good.zip"), evil = Path.Combine(work, "evil.zip"), flat = Path.Combine(work, "FlatMod.zip");
        Zip(zip, "Pack/ModA/ModInfo.xml", "Pack/ModA/Config/x.xml", "Pack/ModB/ModInfo.xml");
        Zip(evil, "ModInfo.xml", "../../escaped.txt");
        Zip(flat, "ModInfo.xml", "Config/x.xml");
        Check("mods: installs a pack", string.Join(",", s.InstallMod(zip).OrderBy(x => x)) == "ModA,ModB" && File.Exists(Path.Combine(s.ModsDir, "ModA", "Config", "x.xml")));
        Check("mods: installs a zip without a folder", s.InstallMod(flat).Single() == "FlatMod" && File.Exists(Path.Combine(s.ModsDir, "FlatMod", "ModInfo.xml")));
        File.WriteAllText(Path.Combine(work, "text.zip"), "not a zip");
        Check("mods: refuses a file that is not a zip", Throws(() => s.InstallMod(Path.Combine(work, "text.zip"))));
        Check("mods: will not overwrite", Throws(() => s.InstallMod(zip)));
        Check("mods: refuses unsafe zip", Throws(() => s.InstallMod(evil)) && !File.Exists(Path.Combine(Path.GetDirectoryName(s.Dir), "escaped.txt")) && !File.Exists(Path.Combine(s.Dir, "escaped.txt")));
        s.SetModEnabled(s.Mods().First(m => m.Folder == "ModB"), false);
        s.DeleteMod(s.Mods().First(m => m.Folder == "ModA"), IntPtr.Zero);
        s.DeleteMod(s.Mods().First(m => m.Folder == "ModB"), IntPtr.Zero);
        Check("mods: deletes, whether on or off, and only the one asked for", !Directory.Exists(Path.Combine(s.ModsDir, "ModA")) && !Directory.Exists(Path.Combine(s.ModsOffDir, "ModB")) && s.Mods().Any(m => m.Folder == "FlatMod") && s.Mods().Any(m => m.Folder == mod.Folder));
        Check("mods: will not delete folders from elsewhere", Throws(() => s.DeleteMod(new ModInfo { Folder = "userdata", FullPath = data }, IntPtr.Zero)) && Directory.Exists(data));
        Check("mods: leaves no temp folders", Directory.GetDirectories(s.Dir, "mod-install-*").Length == 0);

        // admins
        string af = Path.Combine(work, "serveradmin.xml"), me = "76561198000000005";
        string original = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<!-- keep me -->\r\n<adminTools>\r\n  <users>\r\n    <!-- <user platform=\"Steam\" userid=\"76561198021925107\" name=\"Hint\" permission_level=\"0\" /> -->\r\n  </users>\r\n  <commands>\r\n    <permission cmd=\"dm\" permission_level=\"0\" />\r\n  </commands>\r\n</adminTools>";
        File.WriteAllText(af, original);
        Func<List<AccessEntry>> list = () => AccessEntry.Load(af).Where(x => x.Kind == "Admin").ToList();
        Check("admins: examples in comments are not admins", list().Count == 0);
        AdminList.Add(af, "Steam_" + me, "A \"B\" <c> & d", 0);
        Check("admins: added with an awkward name", list().Single().Id == "Steam_" + me && list()[0].Name == "A \"B\" <c> & d" && list()[0].Level == "0");
        AdminList.Add(af, "Steam_" + me, "", 5);
        Check("admins: adding again changes the level only", list().Single().Level == "5" && list()[0].Name == "A \"B\" <c> & d");
        AdminList.Add(af, "Steam_76561198000000006", "Two", 1);
        AdminList.Remove(af, "Steam_76561198000000006");
        AdminList.Remove(af, "Steam_" + me);
        Check("admins: removing everyone gives back the original file", File.ReadAllText(af) == original);
        Check("admins: missing file is left for the game to make", Throws(() => AdminList.Add(Path.Combine(work, "none.xml"), "Steam_" + me, "", 0)) && !File.Exists(Path.Combine(work, "none.xml")));
        File.WriteAllText(af, "<adminTools><users>");
        Check("admins: broken file is not touched", Throws(() => AdminList.Add(af, "Steam_" + me, "", 0)) && File.ReadAllText(af) == "<adminTools><users>");
        Check("steam id: every usual form", new[] { me, " " + me + " ", "Steam_" + me, "https://steamcommunity.com/profiles/" + me + "/", "steamcommunity.com/profiles/" + me, "[U:1:39734277]", "STEAM_0:1:19867138" }.All(x => AdminList.SteamId(x) == me));
        Check("steam id: anything else refused", new[] { "", "Mara", "7656119800000000", me + "1", "12345678901234567", "https://steamcommunity.com/id/mara", me + "\" 0", "https://evil.example/profiles/" + me }.All(x => Throws(() => AdminList.SteamId(x))));

        // network copy cannot control anything
        var remote = new GameServer(@"\\some-pc\server");
        Check("remote: control refused", remote.Remote && Throws(() => remote.RequireLocal()) && Throws(() => remote.UserDataDir(null)) && remote.FindProcess() == null);

        // process, log, commands
        string log = s.Start();
        Check("server: starts", Wait(() => Up(s), 5));
        Check("server: second start refused", Throws(() => s.Start()));
        Check("mods: refused while running", Throws(() => s.SetModEnabled(mod, false)) && Throws(() => s.DeleteMod(mod, IntPtr.Zero)) && Directory.Exists(mod.FullPath));
        var info = new LogInfo { Path = log };
        long pos = 0;
        Check("log: sees ready", Wait(() => { if (!File.Exists(log)) return false; Logs.Scan(Logs.ReadFrom(log, ref pos, 1 << 20), info); return info.Ready && info.Fps != null; }, 10));
        Check("log: reads details", info.Version == "V 3.5.0 (b16)" && info.Fps == "39.80" && info.UserDataDir == data);
        int port = int.Parse(s.Config.Get("TelnetPort"));
        using (var t = new TelnetClient())
        {
            t.Connect(port, "");
            var p = Player.Parse(t.Query("lp", Player.ListEnd, 5000) ?? new List<string>());
            Check("players: parsed, including a comma in a name", p.Count == 2 && p[0].Name == "Mara, the Builder" && p[0].Level == "12" && p[1].Ping == "41" && p[1].PlatformId == "Steam_76561190000000002");
            Check("commands: query timeout returns null", t.Query("say hi", Player.ListEnd, 500) == null);
            t.Send("say a\r\nshutdown");
            Thread.Sleep(500);
            Check("commands: line breaks cannot smuggle a second command", Up(s) && File.ReadAllLines(Path.Combine(s.Dir, "commands.txt")).Last() == "say a  shutdown");

            string region = Path.Combine(data, "Saves", "Navezgane", "MyGame", "region.7rg");
            using (new FileStream(region, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                Check("backup: works on files the server has open", File.Exists(Backups.Create(s, data, root, false)));
            string bak = Backups.List(root).First().Path;
            Check("restore: refused while running", Throws(() => Backups.Restore(s, data, bak)));
            t.Send("shutdown");
            Check("server: shuts down", Wait(() => !Up(s), 10));
            Logs.Scan(Logs.ReadFrom(log, ref pos, 1 << 20), info);
            Check("log: sees clean exit", info.CleanExit);

            File.WriteAllText(region, "changed later");
            var old = Backups.Restore(s, data, bak);
            Check("restore: brings back old save", File.ReadAllText(region) == "original save");
            Check("restore: keeps replaced save", old.Any(o => File.Exists(Path.Combine(o, "Navezgane", "MyGame", "region.7rg")) && File.ReadAllText(Path.Combine(o, "Navezgane", "MyGame", "region.7rg")) == "changed later"));
            File.WriteAllText(Path.Combine(work, "broken.zip"), "not a zip");
            bool threw = false;
            try { Backups.Restore(s, data, Path.Combine(work, "broken.zip")); } catch (Exception) { threw = true; }
            Check("restore: broken zip leaves save alone", threw && File.ReadAllText(region) == "original save");
        }
        for (int i = 1; i <= 5; i++) File.WriteAllText(Path.Combine(root, "auto_2020-01-0" + i + "_00-00-00.zip"), "x");
        Backups.Prune(root, 2);
        Check("backup: pruning keeps newest and manual ones", Directory.GetFiles(root, "auto_*.zip").Select(f => Path.GetFileName(f)).OrderBy(x => x).First().StartsWith("auto_2020-01-04") && Directory.GetFiles(root, "manual_*.zip").Length == 1);

        // command port password
        File.WriteAllText(Path.Combine(s.Dir, "fakepassword.txt"), "hunter");
        log = s.Start(); pos = 0; info = new LogInfo();
        Wait(() => { if (!File.Exists(log)) return false; Logs.Scan(Logs.ReadFrom(log, ref pos, 1 << 20), info); return info.Ready; }, 10);
        using (var t = new TelnetClient())
        {
            Check("commands: wrong password reported", Throws(() => t.Connect(port, "bad")));
            t.Connect(port, "hunter");
            Check("commands: right password works", t.Connected);
            t.Send("shutdown");
            Wait(() => !Up(s), 10);
        }
        File.Delete(Path.Combine(s.Dir, "fakepassword.txt"));

        // real failure text from the server's own log
        var epic = new LogInfo();
        Logs.Scan("2026-12-31T08:16:10 7.896 ERR Error starting dedicated server: Failed initializing cross platform user:\r\n2026-12-31T08:16:10 7.896 ERR NoLoginTicket: \r\n2026-12-31T08:16:13 10.702 INF OnApplicationQuit\r\n", epic);
        Check("log: recognizes the Epic failure", epic.EpicFailure && !epic.Ready && epic.CleanExit);
        Check("log: hides shader noise only", Logs.IsNoise("ERROR: Shader Standard shader is not supported") && !Logs.IsNoise("2026-12-31T08:16:10 7.888 ERR [EOS] Failed"));

        Console.WriteLine(passed + " passed, " + failed + " failed");
        return failed == 0 ? 0 : 1;
    }

    static void Zip(string path, params string[] names)
    {
        using (var fs = File.Create(path))
        using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (string n in names)
                using (var w = new StreamWriter(z.CreateEntry(n).Open())) w.Write("<xml><Name value=\"T\" /></xml>");
    }
}
