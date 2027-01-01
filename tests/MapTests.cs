// MapTests.exe make <server folder>          writes a small world the tests know everything about
// MapTests.exe test <server folder> <work>   checks loading, drawing and exporting it
// MapTests.exe draw <server folder> <world> <out folder>   draws a real world, for looking at
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SevenDaysManager;

static class MapTests
{
    const int N = 512;
    static int failed, passed;
    static void Check(string name, bool ok) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); }

    static void Png(string path, int n, Func<int, int, uint> argb)
    {
        var p = new uint[n * n];
        for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) p[y * n + x] = argb(x, y);
        var e = new PngBitmapEncoder();
        e.Frames.Add(BitmapFrame.Create(BitmapSource.Create(n, n, 96, 96, PixelFormats.Bgra32, null, p, n * 4)));
        using (var f = File.Create(path)) e.Save(f);
    }

    // West is forest, east is snow. A hill in the north, a lake in the south-west, a road along z = 0.
    static void Make(string server)
    {
        string d = Path.Combine(server, "Data", "Worlds", "Navezgane");
        Directory.CreateDirectory(d);
        var h = new byte[N * N * 2];
        for (int z = 0; z < N; z++) for (int x = 0; x < N; x++)
            {
                double b = 50 + Math.Max(0, 60 - Math.Sqrt((x - 256) * (x - 256) + (z - 420) * (z - 420)));
                if (x < 100 && z < 100) b = 40;
                int v = (int)(b * 256);
                h[(z * N + x) * 2] = (byte)v; h[(z * N + x) * 2 + 1] = (byte)(v >> 8);
            }
        File.WriteAllBytes(Path.Combine(d, "dtm.raw"), h);
        Png(Path.Combine(d, "biomes.png"), 64, (x, y) => x < 32 ? 0xFF004000u : 0xFFFFFFFFu);
        Png(Path.Combine(d, "splat3_processed.png"), N, (x, y) => y >= 253 && y < 258 ? 0x00FF0000u : 0u);
        Png(Path.Combine(d, "splat4_processed.png"), N, (x, y) => x < 100 && y >= N - 100 ? 0x0000FF30u : 0u);
        File.WriteAllText(Path.Combine(d, "prefabs.xml"), "<prefabs>"
            + "<decoration type=\"model\" name=\"trader_test\" position=\"100,50,100\" rotation=\"1\" />"
            + "<decoration type=\"model\" name=\"big_tower_01\" position=\"-150,50,150\" rotation=\"0\" />"
            + "<decoration type=\"model\" name=\"part_door\" position=\"0,50,0\" rotation=\"0\" /></prefabs>");
        string p = Path.Combine(server, "Data", "Prefabs", "POIs"), c = Path.Combine(server, "Data", "Config");
        Directory.CreateDirectory(p); Directory.CreateDirectory(c);
        File.WriteAllText(Path.Combine(p, "trader_test.xml"), "<prefab><property name=\"PrefabSize\" value=\"60, 10, 20\" /><property name=\"TraderArea\" value=\"True\" /></prefab>");
        File.WriteAllText(Path.Combine(p, "big_tower_01.xml"), "<prefab><property name=\"PrefabSize\" value=\"40, 90, 30\" /><property name=\"DifficultyTier\" value=\"5\" /></prefab>");
        File.WriteAllText(Path.Combine(c, "Localization.csv"), "Key,File,Type,UsedInMainMenu,NoTranslate,KeepLoaded,english,german\r\ntrader_test,POI,POIName,,x,x,\"Trader \"\"T\"\", Ltd\",\r\n");
        string s = Path.Combine(server, "userdata", "Saves", "Navezgane", "MyGame");
        Directory.CreateDirectory(s);
        File.WriteAllText(Path.Combine(s, "players.xml"), "<persistentplayerdata>"
            + "<player platform=\"EOS\" userid=\"1\" nativeplatform=\"Steam\" nativeuserid=\"76561190000000001\" playername=\"Mara, the Builder\" position=\"0,50,0\"><lpblock pos=\"50,50,-60\" /><bedroll pos=\"52,50,-62\" /></player>"
            + "<player platform=\"Steam\" userid=\"9\" playername=\"Away\" position=\"-200,50,-20\" /></persistentplayerdata>");
    }

    static Color At(BitmapSource b, double u, double v, double scale)
    {
        var px = new byte[4];
        new FormatConvertedBitmap(b, PixelFormats.Bgr32, null, 0).CopyPixels(new Int32Rect((int)(u * scale), (int)(v * scale), 1, 1), px, 4, 0);
        return Color.FromRgb(px[2], px[1], px[0]);
    }
    static BitmapSource Open(string f) { using (var s = File.OpenRead(f)) return BitmapDecoder.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0]; }
    static bool Near(Color a, Color b, int d) { return Math.Abs(a.R - b.R) <= d && Math.Abs(a.G - b.G) <= d && Math.Abs(a.B - b.B) <= d; }

    static void Test(string server, string work)
    {
        string ud = Path.Combine(server, "userdata"), dir = Path.Combine(server, "Data", "Worlds", "Navezgane");
        Check("map: finds the world", WorldMap.Find(server, ud).Single().Name == "Navezgane");
        WorldMap m = WorldMap.Load(dir, server, ud);
        Check("map: size", m.Size == N);
        Check("map: hill is in the north", m.HeightAt(256, N - 1 - 420) > 105 && m.HeightAt(256, 420) < 51);
        Check("map: biomes west and east", m.BiomeAt(20, 200) == "Forest" && m.BiomeAt(500, 200) == "Snow");
        Check("map: coordinates", m.Coordinates(356.5, 155.5) == "100 N  100 E" && m.Coordinates(0.5, 511.5) == "256 S  256 W");
        Check("map: leaves out parts", m.Pois.Count == 2);
        Poi t = m.Pois[0], b = m.Pois[1];
        Check("map: trader name, and turned footprint", t.Trader && t.Name == "Trader \"T\", Ltd" && t.W == 20 && t.H == 60 && t.U == 356 && t.V == 96);
        Check("map: name made from the file when there is none", b.Name == "Big tower" && b.Tier == 5 && b.V == 76);

        var online = Player.Parse(new[] { "1. id=171, Mara, the Builder, pos=(-40.5, 60.0, 30.0), rot=(0.0, 0.0, 0.0), remote=True, health=100, deaths=2, zombies=48, players=0, score=46, level=12, pltfmid=Steam_76561190000000001, crossid=EOS_1, ip=10.0.0.2, ping=23" });
        LiveData live = m.ReadSave(Path.Combine(ud, "Saves", "Navezgane", "MyGame", "players.xml"), online, 41);
        Marker on = live.Players.Single(p => p.Online), off = live.Players.Single(p => !p.Online);
        Check("map: online player position", on.U == 215.5 && on.V == 226);
        Check("map: only absent players count as offline", off.Name == "Away" && off.U == 56 && off.V == 276);
        Check("map: land claim and bedroll", live.Claims.Count(c => !c.Bed && c.U == 306.5 && c.V == 315.5) == 1 && live.Claims.Count(c => c.Bed) == 1);
        Check("map: no save yet is fine", m.ReadSave(Path.Combine(work, "nope.xml"), null, 41).Players.Count == 0);

        var o = new MapOptions { Labels = LabelMode.None, Shading = false, Buildings = false, Traders = false };
        string f = Path.Combine(work, "full.png");
        m.Export(f, new Rect(0, 0, N, N), 2048, o, live, null, CancellationToken.None);
        BitmapSource img = Open(f);
        Check("export: size", img.PixelWidth == 2048 && img.PixelHeight == 2048);
        Check("export: water, road and biomes in the right places",
            At(img, 50, 470, 4).B > At(img, 50, 470, 4).R + 40 && Near(At(img, 400, 255, 4), WorldMap.Rgb(0x4B4A4D), 6)
            && Near(At(img, 60, 60, 4), WorldMap.BiomeColor(0, MapStyle.Terrain), 14) && Near(At(img, 480, 60, 4), WorldMap.BiomeColor(3, MapStyle.Terrain), 24));
        Check("export: no seam between tiles", Near(At(img, 255.75, 400, 4), At(img, 256.25, 400, 4), 25) && Near(At(img, 100, 255.9 + 60, 4), At(img, 100, 256.1 + 60, 4), 3));
        Check("export: players stay out unless asked", Near(At(img, on.U, on.V, 4), WorldMap.BiomeColor(0, MapStyle.Terrain), 24));
        o.Players = true; o.Water = false;
        f = Path.Combine(work, "view.jpg");
        m.Export(f, new Rect(156, 156, 200, 100), 1000, o, live, null, CancellationToken.None);
        img = Open(f);
        Check("export: part of the map, as JPEG", img.PixelWidth == 1000 && img.PixelHeight == 500);
        Check("export: player marker drawn where the player is", Near(At(img, on.U - 156, on.V - 156, 5), Color.FromRgb(0x35, 0xC4, 0x6A), 30));
        foreach (MapStyle s in Enum.GetValues(typeof(MapStyle)))
            m.Export(Path.Combine(work, "style_" + s + ".png"), new Rect(0, 0, N, N), 900, new MapOptions { Style = s, Labels = LabelMode.All, Grid = true, Legend = true, Players = true, OfflinePlayers = true, Claims = true }, live, null, CancellationToken.None);
        Check("export: every style with everything on", Directory.GetFiles(work, "style_*.png").Length == 3);
        var cancel = new CancellationTokenSource();
        bool stopped = false;
        try { m.Export(Path.Combine(work, "cancel.png"), new Rect(0, 0, N, N), 4096, o, live, p => cancel.Cancel(), cancel.Token); } catch (OperationCanceledException) { stopped = true; }
        Check("export: cancel leaves no file", stopped && Directory.GetFiles(work, "cancel*").Length == 0);
        File.WriteAllBytes(Path.Combine(dir, "dtm_processed.raw"), new byte[1000]);
        bool refused = false;
        try { WorldMap.Load(dir, server, ud); } catch (UserError) { refused = true; }
        File.Delete(Path.Combine(dir, "dtm_processed.raw"));
        Check("map: damaged world reported", refused);
        var things = Thing.Parse(new[] {
            "1. id=171, [type=EntityPlayer, name=Mara, id=171], pos=(10.0, 60.0, 5.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=True, dead=False, health=100",
            "2. id=300, [type=EntityZombieCop, name=zombieFatCop, id=300], pos=(-90.5, 60.0, 90.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=False, health=90",
            "3. id=301, [type=EntityZombie, name=zombieArlene, id=301], pos=(1.0, 60.0, 1.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=True, health=0",
            "4. id=302, [type=EntityVulture, name=animalZombieVulture, id=302], pos=(2.0, 60.0, 2.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=False, health=9",
            "5. id=303, [type=EntityVGyroCopter, name=vehicleGyrocopter, id=303], pos=(3.0, 60.0, 3.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=False, health=9",
            "6. id=304, [type=EntityBackpack, name=Backpack, id=304], pos=(4.0, 60.0, 4.0), rot=(0.0, 0.0, 0.0), lifetime=99.0, remote=False, dead=False",
            "7. id=305, [type=EntityTrader, name=npcTraderJen, id=305], pos=(5.0, 60.0, 5.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=False, health=9", "Total of 7 in the game" });
        Check("live: sorts zombies, animals, vehicles and drops, skipping the dead", string.Join(",", things.Select(x => x.Kind)) == "Zombie,Animal,Vehicle,Drop" && things[0].X == -90.5);
        live.Things = things; live.Trails.Add(new[] { new Point(100, 200), new Point(140, 200), new Point(400, 200) });
        o = new MapOptions { Labels = LabelMode.None, Shading = false, Zombies = true, Trails = true };
        f = Path.Combine(work, "live.png");
        m.Export(f, new Rect(0, 0, N, N), 2048, o, live, null, CancellationToken.None);
        img = Open(f);
        Check("live: zombie drawn in place", Near(At(img, 165.5, 166, 4), WorldMap.Rgb(0xE5484D), 30));
        Check("live: trail drawn, but not across a teleport", At(img, 120, 200, 4).G > 150 && At(img, 120, 200, 4).R < 100 && !Near(At(img, 300, 200, 4), At(img, 120, 200, 4), 40));
        o.HidePeople();
        m.Export(f, new Rect(0, 0, N, N), 2048, o, live, null, CancellationToken.None);
        Check("live: all of it stays out of shared pictures", !Near(At(Open(f), 165.5, 166, 4), WorldMap.Rgb(0xE5484D), 60) && !Near(At(Open(f), 120, 200, 4), At(img, 120, 200, 4), 20));

        string tower = m.Pois[1].Key;
        m.Apply(new MapEdits { Places = { new PlaceEdit { Key = tower, Name = "HQ", Icon = "dot", Color = "#4CD07D" } },
            Markers = { new MapMarker { Id = "1", Name = "Camp", Icon = "dot", Color = "#4FD1E0", X = -40, Z = -60, Private = true } } });
        o = new MapOptions { Labels = LabelMode.None, Shading = false };
        m.Export(f, new Rect(0, 0, N, N), 2048, o, null, null, CancellationToken.None);
        img = Open(f);
        Check("edits: place renamed, and its icon drawn in the middle of it", m.Pois[1].Name == "HQ" && m.Pois[1].Edited && Near(At(img, m.Pois[1].U + 20, m.Pois[1].V + 15, 4), WorldMap.Rgb(0x4CD07D), 30));
        Check("edits: marker drawn in place", Near(At(img, 216, 316, 4), WorldMap.Rgb(0x4FD1E0), 30));
        o.HidePeople();
        m.Export(f, new Rect(0, 0, N, N), 2048, o, null, null, CancellationToken.None);
        Check("edits: private marker stays out of shared pictures", !Near(At(Open(f), 216, 316, 4), WorldMap.Rgb(0x4FD1E0), 60));
        m.Apply(new MapEdits());
        Check("edits: undone", m.Pois[1].Name == "Big tower" && m.Pois[1].Icon == "" && m.Markers.Count == 0);

        var log = new LogInfo();
        Logs.Scan("2026-12-31T09:19:12 115.714 INF createWorld: Example Valley, Example Valley (src: UserDataPath, DeviceLocal), MyGame, GameModeSurvival\r\n2026-12-31T09:20:25 188.884 INF createWorld() done\r\n", log);
        Check("log: finds a random world's name", log.World == "Example Valley");
    }

    static void Draw(string server, string world, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var w = Stopwatch.StartNew();
        WorldMap m = WorldMap.Load(Path.Combine(server, "Data", "Worlds", world), server, null);
        Console.WriteLine(world + ": loaded in " + w.ElapsedMilliseconds + " ms, " + m.Pois.Count + " places, " + m.Pois.Count(p => p.W == 0) + " without a size");
        var full = new Rect(0, 0, m.Size, m.Size);
        foreach (int px in new[] { 1400, 8192, 12288 })
        {
            w.Restart();
            string f = Path.Combine(outDir, world + "_" + px + ".png");
            m.Export(f, full, px, new MapOptions { Legend = true, Grid = px == 1400 }, null, null, CancellationToken.None);
            Console.WriteLine(px + ": " + w.ElapsedMilliseconds + " ms, " + new FileInfo(f).Length / 1048576 + " MB file, peak memory " + Process.GetCurrentProcess().PeakWorkingSet64 / 1048576 + " MB");
        }
        Poi t = m.Pois[0];
        m.Export(Path.Combine(outDir, world + "_close.png"), new Rect(Math.Max(0, t.U - 350), Math.Max(0, t.V - 250), 700, 500), 1400, new MapOptions { Labels = LabelMode.All }, null, null, CancellationToken.None);
    }

    [STAThread]
    static int Main(string[] a)
    {
        if (a[0] == "make") { Make(a[1]); return 0; }
        if (a[0] == "draw") { Draw(a[1], a[2], a[3]); return 0; }
        Test(a[1], a[2]);
        Console.WriteLine(passed + " passed, " + failed + " failed");
        return failed == 0 ? 0 : 1;
    }
}
