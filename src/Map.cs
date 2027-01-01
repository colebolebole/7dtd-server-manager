// Reads a world's files and draws it. Used by the Map tab, the image export and the tests.
//
// File formats (checked against the worlds that ship with V3.5.0):
//   dtm.raw      16-bit heights, 256 steps per block, first row is the south edge
//   *.png        first row is the north edge
//   splat3       red = asphalt, green = gravel, blue = concrete
//   splat4       green = water, blue = water level
//   prefabs.xml  position is the south-west corner, world centre is 0,0
// In here "map" coordinates are blocks from the north-west corner: u to the east, v to the south.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;

namespace SevenDaysManager
{
    public class Poi
    {
        public string Id, Name;
        public double U, V, W, H;   // footprint in map coordinates
        public int Tier;
        public bool Trader, Filler;  // filler: an empty plot without a name of its own
        // The user's changes
        public string Key, Original, Icon = "", Color = "", Note = "";
        public bool Hidden, Edited;
    }

    public class Claim { public double U, V; public string Owner; public bool Bed; }
    public class Marker { public double U, V; public string Name; public bool Online; }

    public enum ThingKind { Zombie, Animal, Vehicle, Drop }

    // Anything besides players that the server's "le" command lists.
    public class Thing
    {
        public ThingKind Kind;
        public double X, Z;
        public static List<Thing> Parse(IEnumerable<string> lines)
        {
            var r = new List<Thing>();
            foreach (string l in lines)
            {
                Match m = Regex.Match(l, "\\. id=\\d+, .*?\\[type=(\\w+)"), at = Regex.Match(l, ".*, pos=\\(([-\\d.]+), [-\\d.]+, ([-\\d.]+)\\)");
                if (!m.Success || !at.Success || l.Contains(", dead=True")) continue;
                ThingKind k;
                string t = m.Groups[1].Value;
                if (t.StartsWith("EntityZombie")) k = ThingKind.Zombie;
                else if (t.StartsWith("EntityAnimal") || t == "EntityEnemyAnimal" || t == "EntityVulture" || t == "EntitySwarm") k = ThingKind.Animal;
                else if (Regex.IsMatch(t, "^Entity(V[A-Z]\\w*|Motorcycle|Bicycle|Minibike)$")) k = ThingKind.Vehicle;
                else if (t == "EntitySupplyCrate" || t == "EntityBackpack") k = ThingKind.Drop;
                else continue;
                double x, z;
                if (double.TryParse(at.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                    && double.TryParse(at.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out z)) r.Add(new Thing { Kind = k, X = x, Z = z });
            }
            return r;
        }
    }

    public enum MapStyle { Terrain, Biomes, Height }
    public enum LabelMode { None, Traders, Notable, All }

    public class MapOptions
    {
        public MapStyle Style = MapStyle.Terrain;
        public LabelMode Labels = LabelMode.Notable;
        public bool Shading = true, Water = true, Roads = true, Buildings = true, Traders = true, Grid, Legend;
        public bool Markers = true, PrivateMarkers = true;
        public bool Players, OfflinePlayers, Claims, Trails, Zombies, Animals, Vehicles, Drops;
        public double TextScale = 1;
        // For pictures to share: nothing that shows where people are or live.
        public void HidePeople() { Players = OfflinePlayers = Claims = Trails = Zombies = Animals = Vehicles = Drops = PrivateMarkers = false; }
        public bool Shows(ThingKind k) { return k == ThingKind.Zombie ? Zombies : k == ThingKind.Animal ? Animals : k == ThingKind.Vehicle ? Vehicles : Drops; }
        public string BaseKey() { return Style + "|" + Shading + "|" + Water + "|" + Roads; }
    }

    // Positions that change while the server runs.
    public class LiveData
    {
        public List<Marker> Players = new List<Marker>();
        public List<Claim> Claims = new List<Claim>();
        public List<Thing> Things = new List<Thing>();
        public List<Point[]> Trails = new List<Point[]>();   // map coordinates, oldest first
        public int ClaimSize = 41;
    }

    public class WorldFolder
    {
        public string Name, Path;
        public override string ToString() { return Name; }
    }

    public class WorldMap
    {
        public string Name;
        public int Size;
        public List<Poi> Pois = new List<Poi>();
        public List<MapMarker> Markers = new List<MapMarker>();
        ushort[] height;            // south row first
        byte[] water;               // level, 0 = none; north row first
        byte[] road;                // two bits of type, six of strength; north row first
        byte[] biome; int biomeSize;
        const int Asphalt = 1, Gravel = 2;

        // ------------------------------------------------ finding and loading
        public static List<WorldFolder> Find(string serverDir, string userData)
        {
            var roots = new List<string> { Path.Combine(serverDir, "Data", "Worlds") };
            string mods = Path.Combine(serverDir, "Mods");
            if (Directory.Exists(mods)) roots.AddRange(Directory.GetDirectories(mods).Select(d => Path.Combine(d, "Worlds")));
            if (userData != null) roots.Insert(0, Path.Combine(userData, "GeneratedWorlds"));
            var r = new List<WorldFolder>();
            foreach (string root in roots.Where(Directory.Exists))
                foreach (string d in Directory.GetDirectories(root))
                    if (File.Exists(Path.Combine(d, "dtm.raw")) && File.Exists(Path.Combine(d, "biomes.png"))
                        && !r.Any(w => w.Name.Equals(Path.GetFileName(d), StringComparison.OrdinalIgnoreCase)))
                        r.Add(new WorldFolder { Name = Path.GetFileName(d), Path = d });
            return r;
        }

        public static WorldMap Load(string dir, string serverDir, string userData)
        {
            var m = new WorldMap { Name = Path.GetFileName(dir) };
            string f = First(dir, "dtm_processed.raw", "dtm.raw");
            byte[] raw;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                m.Size = (int)Math.Round(Math.Sqrt(fs.Length / 2.0));
                if ((long)m.Size * m.Size * 2 != fs.Length || m.Size < 64) throw new UserError("This world's height map is not a size this app understands.");
                raw = new byte[fs.Length];
                int got = 0, r;
                while (got < raw.Length && (r = fs.Read(raw, got, raw.Length - got)) > 0) got += r;
            }
            int n = m.Size;
            m.height = new ushort[n * n];
            Buffer.BlockCopy(raw, 0, m.height, 0, raw.Length);
            raw = null;

            var px = Path.Combine(dir, "biomes.png");
            byte[] biome = null;
            int bs = 0;
            ReadPng(px, (w, h) => { bs = w; biome = new byte[w * h]; }, (i, b, g, r, a) => biome[i] = BiomeIndex(r, g, b));
            m.biome = biome; m.biomeSize = bs;

            var road = new byte[n * n];
            f = First(dir, "splat3_processed.png", "splat3.png");
            if (f != null)
                ReadPng(f, (w, h) => Need(w, n), (i, b, g, r, a) =>
                {
                    int hard = Math.Max(r, b);
                    if (hard >= g && hard > 7) road[i] = (byte)(Asphalt | (hard & 0xFC));
                    else if (g > 7) road[i] = (byte)(Gravel | (g & 0xFC));
                });
            m.road = road;
            var water = new byte[n * n];
            f = First(dir, "splat4_processed.png", "splat4.png");
            if (f != null) ReadPng(f, (w, h) => Need(w, n), (i, b, g, r, a) => { if (g > 127) water[i] = b; });
            m.water = water;
            m.LoadPois(dir, serverDir, userData);
            return m;
        }

        static void Need(int got, int want) { if (got != want) throw new UserError("This world's images do not match its size."); }
        static string First(string dir, params string[] names)
        {
            return names.Select(n => Path.Combine(dir, n)).FirstOrDefault(File.Exists);
        }

        // Decodes a few rows at a time, so big worlds do not need hundreds of MB at once.
        static void ReadPng(string path, Action<int, int> size, Action<int, byte, byte, byte, byte> pixel)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                BitmapSource s = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
                if (s.Format != PixelFormats.Bgra32) s = new FormatConvertedBitmap(s, PixelFormats.Bgra32, null, 0);
                int w = s.PixelWidth, h = s.PixelHeight;
                if (w != h) throw new UserError(Path.GetFileName(path) + " is not square.");
                size(w, h);
                const int rows = 128;
                var buf = new byte[w * 4 * rows];
                for (int y = 0; y < h; y += rows)
                {
                    int c = Math.Min(rows, h - y);
                    s.CopyPixels(new Int32Rect(0, y, w, c), buf, w * 4, 0);
                    int o = y * w;
                    for (int i = 0; i < w * c; i++) pixel(o + i, buf[i * 4], buf[i * 4 + 1], buf[i * 4 + 2], buf[i * 4 + 3]);
                }
            }
        }

        // ------------------------------------------------ biomes
        public static readonly string[] BiomeNames = { "Forest", "Burnt forest", "Desert", "Snow", "Wasteland" };
        static readonly int[] BiomeFile = { 0x004000, 0xBA00FF, 0xFFE477, 0xFFFFFF, 0xFFA800 };
        static readonly int[] TerrainColors = { 0x64803F, 0x6A5A4E, 0xCDB37B, 0xE3E9EC, 0x93836C };
        static readonly int[] BiomeColors = { 0x3F8F46, 0x8A4FA3, 0xE8C860, 0xF2F5F7, 0xD9822B };
        static byte BiomeIndex(int r, int g, int b)
        {
            int best = 0, dist = int.MaxValue;
            for (int i = 0; i < BiomeFile.Length; i++)
            {
                int dr = r - (BiomeFile[i] >> 16), dg = g - (BiomeFile[i] >> 8 & 255), db = b - (BiomeFile[i] & 255);
                int d = dr * dr + dg * dg + db * db;
                if (d < dist) { dist = d; best = i; if (d == 0) break; }
            }
            return (byte)best;
        }
        public static Color BiomeColor(int i, MapStyle s) { return Rgb((s == MapStyle.Biomes ? BiomeColors : TerrainColors)[i]); }
        public static Color Rgb(int c) { return Color.FromRgb((byte)(c >> 16), (byte)(c >> 8), (byte)c); }

        // Lets go of the ground data once it has been drawn, when only positions are still needed.
        public void DropGround() { height = null; water = road = biome = null; }

        // Shows the user's changes on top of what the world's files say.
        public void Apply(MapEdits e)
        {
            var by = new Dictionary<string, PlaceEdit>();
            foreach (PlaceEdit p in e.Places) by[p.Key] = p;
            foreach (Poi p in Pois)
            {
                PlaceEdit c;
                p.Edited = by.TryGetValue(p.Key, out c);
                if (c == null) c = new PlaceEdit();
                p.Name = c.Name == "" ? p.Original : c.Name;
                p.Icon = c.Icon; p.Color = c.Color; p.Note = c.Note; p.Hidden = c.Hidden;
            }
            Markers = e.Markers;
        }

        // ------------------------------------------------ lookups in map coordinates
        public double HeightAt(double u, double v)
        {
            int x = Math.Max(0, Math.Min(Size - 1, (int)u)), y = Math.Max(0, Math.Min(Size - 1, (int)v));
            return height[(Size - 1 - y) * Size + x] / 256.0;
        }
        public string BiomeAt(double u, double v)
        {
            int x = Math.Max(0, Math.Min(biomeSize - 1, (int)(u * biomeSize / Size))), y = Math.Max(0, Math.Min(biomeSize - 1, (int)(v * biomeSize / Size)));
            return BiomeNames[biome[y * biomeSize + x]];
        }
        public Point ToMap(double x, double z) { return new Point(x + Size / 2.0, Size / 2.0 - z); }
        public Point ToGame(Point p) { return new Point(p.X - Size / 2.0, Size / 2.0 - p.Y); }
        // Same style as the game shows: "1200 N  340 W"
        public string Coordinates(double u, double v)
        {
            int e = (int)Math.Floor(u - Size / 2.0), n = (int)Math.Floor(Size / 2.0 - v);
            return Math.Abs(n) + (n < 0 ? " S  " : " N  ") + Math.Abs(e) + (e < 0 ? " W" : " E");
        }

        // ------------------------------------------------ the ground picture
        static int Lerp(int a, int b, double t)
        {
            int r = (int)((a >> 16) + ((b >> 16) - (a >> 16)) * t), g = (int)((a >> 8 & 255) + ((b >> 8 & 255) - (a >> 8 & 255)) * t), l = (int)((a & 255) + ((b & 255) - (a & 255)) * t);
            return r << 16 | g << 8 | l;
        }
        static int Scale(int c, double f)
        {
            return Math.Min(255, (int)((c >> 16) * f)) << 16 | Math.Min(255, (int)((c >> 8 & 255) * f)) << 8 | Math.Min(255, (int)((c & 255) * f));
        }
        static readonly int[] Ramp = { 0x3E6B52, 0x7E9C5E, 0xD6CB8C, 0xB98A5A, 0x8C6A57, 0xF4F1EC };
        public static int HeightColor(double h)
        {
            double t = Math.Max(0, Math.Min(0.9999, (h - 20) / 200)) * (Ramp.Length - 1);
            return Lerp(Ramp[(int)t], Ramp[(int)t + 1], t - (int)t);
        }

        int BlockColor(int x, int y, MapOptions o, int[] palette)
        {
            int n = Size, row = (n - 1 - y) * n, i = y * n + x;
            double h = height[row + x] / 256.0;
            if (o.Water && water[i] > 0 && h < water[i] + 0.5)
                return Lerp(0x6AA9C2, 0x234F72, Math.Min(1, Math.Max(0, water[i] - h) / 14));
            int c;
            if (o.Style == MapStyle.Height) c = HeightColor(h);
            else
            {
                // Biome cells cover several blocks, so blend between them.
                double bx = (x + 0.5) * biomeSize / n - 0.5, by = (y + 0.5) * biomeSize / n - 0.5;
                int x0 = Math.Max(0, (int)bx), y0 = Math.Max(0, (int)by), x1 = Math.Min(biomeSize - 1, x0 + 1), y1 = Math.Min(biomeSize - 1, y0 + 1);
                byte a = biome[y0 * biomeSize + x0], b = biome[y0 * biomeSize + x1], d = biome[y1 * biomeSize + x0], e = biome[y1 * biomeSize + x1];
                if (a == b && b == d && d == e) c = palette[a];
                else
                {
                    double fx = Math.Max(0, bx - x0), fy = Math.Max(0, by - y0);
                    c = Lerp(Lerp(palette[a], palette[b], fx), Lerp(palette[d], palette[e], fx), fy);
                }
                if (o.Style == MapStyle.Terrain) c = Scale(c, 0.92 + Math.Max(0, Math.Min(1, (h - 40) / 160)) * 0.16);
            }
            double shade = 1;
            if (o.Shading)
            {
                int xe = Math.Min(n - 1, x + 1), xw = Math.Max(0, x - 1), rn = Math.Min(n - 1, n - y) * n, rs = Math.Max(0, n - 2 - y) * n;
                double dx = (height[row + xe] - height[row + xw]) / 512.0, dy = (height[rs + x] - height[rn + x]) / 512.0;
                // Light from the north-west.
                double dot = (dx + dy + 1.4) / Math.Sqrt(dx * dx + dy * dy + 1) / 1.4;
                shade = Math.Max(0.45, Math.Min(1.28, 0.5 + 0.5 * dot));
                c = Scale(c, shade);
            }
            if (o.Roads && road[i] != 0)
                c = Lerp(c, Scale((road[i] & 3) == Asphalt ? 0x4B4A4D : 0xB9A27C, 0.6 + 0.4 * shade), Math.Min(1, (road[i] >> 2) / 58.0));
            return c;
        }

        // Fills 'buf' (BGRA) with w x h pixels starting at map position u0,v0; 'step' is blocks per pixel.
        public void RenderBase(byte[] buf, int w, int h, double u0, double v0, double step, MapOptions o)
        {
            int[] palette = o.Style == MapStyle.Biomes ? BiomeColors : TerrainColors;
            int bx0 = (int)Math.Floor(u0) - 1, by0 = (int)Math.Floor(v0) - 1;
            int bw = (int)Math.Ceiling(w * step) + 4, bh = (int)Math.Ceiling(h * step) + 4;
            var block = new int[bw * bh];
            // The game server may be busy on this PC, so leave it half the cores.
            var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
            Parallel.For(0, bh, po, y =>
            {
                int my = by0 + y;
                for (int x = 0; x < bw; x++)
                {
                    int mx = bx0 + x;
                    block[y * bw + x] = mx < 0 || my < 0 || mx >= Size || my >= Size ? 0x20242A : BlockColor(mx, my, o, palette);
                }
            });
            int k = Math.Max(1, Math.Min(6, (int)Math.Ceiling(step)));
            Parallel.For(0, h, po, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int c;
                    if (step >= 1)
                    {
                        int r = 0, g = 0, b = 0;
                        for (int j = 0; j < k; j++)
                        {
                            int py = (int)(v0 + (y + (j + 0.5) / k) * step - by0);
                            for (int i = 0; i < k; i++)
                            {
                                int s = block[py * bw + (int)(u0 + (x + (i + 0.5) / k) * step - bx0)];
                                r += s >> 16; g += s >> 8 & 255; b += s & 255;
                            }
                        }
                        c = r / (k * k) << 16 | g / (k * k) << 8 | b / (k * k);
                    }
                    else
                    {
                        double fx = u0 + (x + 0.5) * step - 0.5 - bx0, fy = v0 + (y + 0.5) * step - 0.5 - by0;
                        int ix = (int)fx, iy = (int)fy, at = iy * bw + ix;
                        c = Lerp(Lerp(block[at], block[at + 1], fx - ix), Lerp(block[at + bw], block[at + bw + 1], fx - ix), fy - iy);
                    }
                    int p = (y * w + x) * 4;
                    buf[p] = (byte)c; buf[p + 1] = (byte)(c >> 8); buf[p + 2] = (byte)(c >> 16); buf[p + 3] = 255;
                }
            });
        }

        // ------------------------------------------------ buildings
        class PrefabInfo { public double X, Z; public int Tier; public bool Trader; }

        void LoadPois(string dir, string serverDir, string userData)
        {
            string f = Path.Combine(dir, "prefabs.xml");
            if (!File.Exists(f)) return;
            var folders = new List<string> { Path.Combine(serverDir, "Data", "Prefabs") };
            if (userData != null) folders.Add(Path.Combine(userData, "LocalPrefabs"));
            string mods = Path.Combine(serverDir, "Mods");
            if (Directory.Exists(mods)) folders.AddRange(Directory.GetDirectories(mods).Select(d => Path.Combine(d, "Prefabs")));
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in folders.Where(Directory.Exists))
                foreach (string x in Directory.GetFiles(p, "*.xml", SearchOption.AllDirectories))
                    files[Path.GetFileNameWithoutExtension(x)] = x;
            Dictionary<string, string> names = PoiNames(Path.Combine(serverDir, "Data", "Config", "Localization.csv"));
            var info = new Dictionary<string, PrefabInfo>(StringComparer.OrdinalIgnoreCase);
            var doc = new XmlDocument();
            doc.Load(f);
            foreach (XmlElement e in doc.SelectNodes("//decoration"))
            {
                string id = e.GetAttribute("name");
                // Parts and road tiles are pieces of other things, not places.
                if (id.StartsWith("part_") || id.StartsWith("rwg_") || id.StartsWith("deco_")) continue;
                double[] pos = Numbers(e.GetAttribute("position"));
                if (pos == null) continue;
                PrefabInfo i;
                if (!info.TryGetValue(id, out i)) info[id] = i = ReadPrefab(files.ContainsKey(id) ? files[id] : null);
                int rot;
                int.TryParse(e.GetAttribute("rotation"), out rot);
                double w = rot % 2 == 0 ? i.X : i.Z, h = rot % 2 == 0 ? i.Z : i.X;
                Point c = ToMap(pos[0], pos[2]);
                string name;
                bool named = names.TryGetValue(id, out name);
                if (!named) name = Pretty(id);
                Pois.Add(new Poi { Id = id, Key = id + "@" + e.GetAttribute("position").Replace(" ", ""), Original = name, Name = name, U = c.X, V = c.Y - h, W = w, H = h, Tier = i.Tier, Trader = i.Trader || id.StartsWith("trader_"),
                    Filler = !named && Regex.IsMatch(id, "^(lot|rubble|remnant)_") });
            }
            Pois = Pois.OrderByDescending(p => p.Trader).ThenByDescending(p => p.Tier).ThenByDescending(p => p.W * p.H).ToList();
        }

        static PrefabInfo ReadPrefab(string file)
        {
            var i = new PrefabInfo();
            if (file == null) return i;
            string t = File.ReadAllText(file);
            Match m = Regex.Match(t, "name=\"PrefabSize\"\\s+value=\"([^\"]+)\"");
            double[] s = m.Success ? Numbers(m.Groups[1].Value) : null;
            if (s != null) { i.X = s[0]; i.Z = s[2]; }
            m = Regex.Match(t, "name=\"DifficultyTier\"\\s+value=\"(\\d+)\"");
            if (m.Success) i.Tier = int.Parse(m.Groups[1].Value);
            i.Trader = Regex.IsMatch(t, "name=\"TraderArea\"\\s+value=\"True\"", RegexOptions.IgnoreCase);
            return i;
        }

        public static double[] Numbers(string s)
        {
            string[] p = s.Trim('(', ')', ' ').Split(',');
            var r = new double[3];
            if (p.Length != 3) return null;
            for (int i = 0; i < 3; i++) if (!double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out r[i])) return null;
            return r;
        }
        static string Pretty(string id)
        {
            string s = Regex.Replace(id, "_?\\d+$", "").Replace('_', ' ');
            return s.Length == 0 ? id : char.ToUpper(s[0]) + s.Substring(1);
        }

        static Dictionary<string, string> PoiNames(string csv)
        {
            var r = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(csv)) return r;
            int col = -1;
            foreach (string l in File.ReadLines(csv))
            {
                if (col < 0) { col = Csv(l).FindIndex(x => x.Equals("english", StringComparison.OrdinalIgnoreCase)); if (col < 0) return r; continue; }
                if (l.IndexOf(",POI,", StringComparison.Ordinal) < 0) continue;
                List<string> c = Csv(l);
                if (c.Count > col && c[1] == "POI" && c[col].Trim() != "") r[c[0]] = c[col].Trim();
            }
            return r;
        }
        public static List<string> Csv(string l)
        {
            var r = new List<string>();
            var s = new StringBuilder();
            bool q = false;
            for (int i = 0; i < l.Length; i++)
            {
                if (l[i] == '"') { if (q && i + 1 < l.Length && l[i + 1] == '"') { s.Append('"'); i++; } else q = !q; }
                else if (l[i] == ',' && !q) { r.Add(s.ToString()); s.Clear(); }
                else s.Append(l[i]);
            }
            r.Add(s.ToString());
            return r;
        }

        // ------------------------------------------------ players and bases from the save
        public LiveData ReadSave(string playersXml, List<Player> online, int claimSize)
        {
            var d = new LiveData { ClaimSize = claimSize };
            var on = online ?? new List<Player>();
            foreach (Player p in on)
                if (p.HasPosition) { Point c = ToMap(p.X, p.Z); d.Players.Add(new Marker { U = c.X, V = c.Y, Name = p.Name, Online = true }); }
            if (playersXml == null || !File.Exists(playersXml)) return d;
            var x = new XmlDocument();
            try { using (var fs = new FileStream(playersXml, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) x.Load(fs); }
            catch (XmlException) { return d; } // being written right now; the next refresh gets it
            foreach (XmlElement e in x.SelectNodes("//player"))
            {
                string name = e.GetAttribute("playername");
                string platform = e.GetAttribute("nativeplatform") + "_" + e.GetAttribute("nativeuserid"), id = e.GetAttribute("platform") + "_" + e.GetAttribute("userid");
                double[] p = Numbers(e.GetAttribute("position"));
                if (p != null && !on.Any(o => o.PlatformId == platform || o.PlatformId == id || o.Name == name))
                {
                    Point c = ToMap(p[0], p[2]);
                    d.Players.Add(new Marker { U = c.X, V = c.Y, Name = name });
                }
                foreach (string kind in new[] { "lpblock", "bedroll" })
                    foreach (XmlElement b in e.GetElementsByTagName(kind))
                    {
                        double[] q = Numbers(b.GetAttribute("pos"));
                        if (q == null) continue;
                        Point c = ToMap(q[0] + 0.5, q[2] + 0.5);
                        d.Claims.Add(new Claim { U = c.X, V = c.Y, Owner = name, Bed = kind == "bedroll" });
                    }
            }
            return d;
        }

        // ------------------------------------------------ everything drawn on top of the ground
        static readonly Typeface Face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        static Brush Solid(byte a, int rgb) { Color c = Rgb(rgb); c.A = a; var b = new SolidColorBrush(c); b.Freeze(); return b; }
        static Pen Line(Brush b, double w) { var p = new Pen(b, w); p.Freeze(); return p; }
        static readonly Brush LabelBack = Solid(185, 0x1B1E22), White = Solid(255, 0xFFFFFF), Gold = Solid(255, 0xF2C230), Roof = Solid(150, 0x3A3431),
            Online = Solid(255, 0x35C46A), Offline = Solid(255, 0x9AA0A6), ClaimFill = Solid(60, 0x2F8FE0), Bed = Solid(255, 0xE86FA0);

        static readonly Brush[] ThingBrushes = { Solid(255, 0xE5484D), Solid(255, 0xF59E42), Solid(255, 0x3FC7D9), Solid(255, 0xB57BEE) };
        static Brush ThingBrush(ThingKind k) { return ThingBrushes[(int)k]; }

        static FormattedText Text(string s, double size, Brush b)
        {
            return new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, b);
        }

        // Draws onto a w x h picture whose top-left is map position u0,v0. 'scale' is pixels per block.
        public void DrawOverlay(DrawingContext dc, double w, double h, double u0, double v0, double scale, double text, MapOptions o, LiveData live)
        {
            var all = new Rect(0, 0, w, h);
            double line = Math.Max(1, text / 11);
            if (o.Grid) DrawGrid(dc, w, h, u0, v0, scale, text, line);
            Func<Poi, Rect> box = p => new Rect((p.U - u0) * scale, (p.V - v0) * scale, p.W * scale, p.H * scale);
            if (o.Buildings)
            {
                Pen edge = Line(Solid(200, 0x1D1917), line * 0.7);
                foreach (Poi p in Pois.Where(p => !p.Hidden))
                {
                    Rect r = box(p);
                    if (r.Width >= 1.5 && r.IntersectsWith(all)) dc.DrawRectangle(Roof, r.Width > 5 ? edge : null, r);
                }
            }
            if (o.Claims && live != null)
            {
                Pen edge = Line(Solid(255, 0x2F8FE0), line * 1.5);
                foreach (Claim c in live.Claims.Where(c => !c.Bed))
                {
                    double s = Math.Max(live.ClaimSize * scale, text * 0.8);
                    dc.DrawRectangle(ClaimFill, edge, new Rect((c.U - u0) * scale - s / 2, (c.V - v0) * scale - s / 2, s, s));
                }
                foreach (Claim c in live.Claims.Where(c => c.Bed))
                    dc.DrawEllipse(Bed, Line(White, line), new Point((c.U - u0) * scale, (c.V - v0) * scale), text * 0.35, text * 0.35);
            }

            if (o.Trails && live != null)
            {
                Pen p = Line(Solid(200, 0x35C46A), line * 2);
                foreach (Point[] t in live.Trails)
                    for (int i = 1; i < t.Length; i++)
                        if ((t[i] - t[i - 1]).Length < 150) // a bigger jump is a teleport or respawn
                            dc.DrawLine(p, new Point((t[i - 1].X - u0) * scale, (t[i - 1].Y - v0) * scale), new Point((t[i].X - u0) * scale, (t[i].Y - v0) * scale));
            }
            if (live != null)
                foreach (Thing t in live.Things.Where(t => o.Shows(t.Kind)).OrderBy(t => t.Kind))
                {
                    Point q = ToMap(t.X, t.Z);
                    var c = new Point((q.X - u0) * scale, (q.Y - v0) * scale);
                    if (!all.Contains(c)) continue;
                    double s = text * (t.Kind == ThingKind.Drop ? 0.45 : 0.32);
                    Pen edge = Line(Solid(255, 0x1B1E22), line);
                    if (t.Kind == ThingKind.Zombie || t.Kind == ThingKind.Animal) dc.DrawEllipse(ThingBrush(t.Kind), edge, c, s, s);
                    else dc.DrawRectangle(ThingBrush(t.Kind), edge, new Rect(c.X - s, c.Y - s, s * 2, s * 2));
                }

            var used = new List<Rect>();
            // Players come first, so building names never hide them.
            if (live != null)
                foreach (Marker m in live.Players.Where(m => m.Online ? o.Players : o.OfflinePlayers).OrderByDescending(m => m.Online))
                {
                    var c = new Point((m.U - u0) * scale, (m.V - v0) * scale);
                    if (!all.Contains(c)) continue;
                    dc.DrawEllipse(m.Online ? Online : Offline, Line(White, line * 1.5), c, text * 0.5, text * 0.5);
                    used.Add(new Rect(c.X - text * 0.5, c.Y - text * 0.5, text, text));
                    Label(dc, m.Name, c, text * 1.1, text * 0.8, White, used, all, true);
                }
            if (o.Claims && live != null)
                foreach (var g in live.Claims.Where(c => !c.Bed))
                    Label(dc, g.Owner + "'s claim", new Point((g.U - u0) * scale, (g.V - v0) * scale), text, live.ClaimSize * scale / 2, Solid(255, 0xA9D4FF), used, all, false);
            if (o.Markers)
                foreach (MapMarker m in Markers.Where(m => o.PrivateMarkers || !m.Private))
                {
                    Point q = ToMap(m.X, m.Z);
                    var c = new Point((q.X - u0) * scale, (q.Y - v0) * scale);
                    if (!all.Contains(c)) continue;
                    Badge(dc, c, text, m.Icon, m.Color, used);
                    Label(dc, m.Name, c, text, text * 1.1, White, used, all, false);
                }
            foreach (Poi p in Pois.Where(p => p.Icon != "" && !p.Hidden && (p.Trader ? o.Traders : o.Buildings)))
            {
                Rect r = box(p);
                var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
                if (all.Contains(c)) Badge(dc, c, text, p.Icon, p.Color, used);
            }
            if (o.Traders)
                foreach (Poi p in Pois.Where(p => p.Trader && !p.Hidden && p.Icon == ""))
                {
                    Rect r = box(p);
                    var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
                    if (!all.Contains(c)) continue;
                    double s = text * 0.6;
                    var g = new StreamGeometry();
                    using (StreamGeometryContext x = g.Open())
                    {
                        x.BeginFigure(new Point(c.X, c.Y - s), true, true);
                        x.PolyLineTo(new[] { new Point(c.X + s, c.Y), new Point(c.X, c.Y + s), new Point(c.X - s, c.Y) }, true, false);
                    }
                    g.Freeze();
                    dc.DrawGeometry(Gold, Line(Solid(255, 0x3A2E05), line), g);
                    used.Add(new Rect(c.X - s, c.Y - s, s * 2, s * 2));
                }
            if (o.Labels != LabelMode.None)
                foreach (Poi p in Pois)
                {
                    if (p.Trader ? !o.Traders : !o.Buildings || (!p.Edited && (o.Labels == LabelMode.Traders || (o.Labels == LabelMode.Notable && p.Tier < 3)))) continue;
                    if (p.Hidden || p.Filler && !p.Edited) continue;
                    Rect r = box(p);
                    var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
                    if (all.Contains(c)) Label(dc, p.Name, c, text, Math.Max(text * (p.Icon == "" ? 0.7 : 1.1), p.Trader ? 0 : r.Height / 2), p.Trader ? Gold : White, used, all, false);
                }
            if (o.Legend) DrawLegend(dc, w, h, scale, text, o);
        }

        static readonly Dictionary<string, Geometry> shapes = MakeShapes();
        static Dictionary<string, Geometry> MakeShapes()
        {
            var r = new Dictionary<string, Geometry>();
            foreach (string[] i in MapIcons.All) { Geometry g = Geometry.Parse(i[2]); g.Freeze(); r[i[0]] = g; }
            return r;
        }
        public static Color ParseColor(string s)
        {
            int c;
            return Rgb(s.Length == 7 && int.TryParse(s.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out c) ? c : 0xF2C230);
        }

        // An icon in its color on a dark disc, so it shows up on any ground.
        static void Badge(DrawingContext dc, Point c, double text, string icon, string color, List<Rect> used)
        {
            Geometry g;
            if (!shapes.TryGetValue(icon, out g)) g = shapes["pin"];
            var b = new SolidColorBrush(ParseColor(color)); b.Freeze();
            double r = text * 0.95, s = text * 1.15 / 24;
            dc.DrawEllipse(Solid(235, 0x1B1E22), Line(b, Math.Max(1, text / 8)), c, r, r);
            dc.PushTransform(new MatrixTransform(s, 0, 0, s, c.X - 12 * s, c.Y - 12 * s));
            dc.DrawGeometry(b, null, g);
            dc.Pop();
            used.Add(new Rect(c.X - r, c.Y - r, r * 2, r * 2));
        }

        // Puts a name below the point, or above if that is taken. Skips it if both are, unless 'must'.
        static void Label(DrawingContext dc, string s, Point c, double size, double gap, Brush b, List<Rect> used, Rect all, bool must)
        {
            FormattedText t = Text(s, size, b);
            double pad = size * 0.3, tw = t.Width + pad * 2, th = t.Height;
            double x = Math.Max(2, Math.Min(all.Width - tw - 2, c.X - tw / 2));
            var spots = new[] { new Rect(x, c.Y + gap, tw, th), new Rect(x, c.Y - gap - th, tw, th) };
            foreach (Rect r in spots)
            {
                bool free = r.Bottom < all.Height && r.Top > 0 && !used.Any(u => u.IntersectsWith(r));
                if (!free && !(must && r == spots[1])) continue;
                dc.DrawRoundedRectangle(LabelBack, null, r, size * 0.2, size * 0.2);
                dc.DrawText(t, new Point(r.X + pad, r.Y));
                used.Add(r);
                return;
            }
        }

        void DrawGrid(DrawingContext dc, double w, double h, double u0, double v0, double scale, double text, double line)
        {
            int step = new[] { 100, 200, 500, 1000, 2000 }.FirstOrDefault(s => s * scale >= text * 7);
            if (step == 0) step = 5000;
            Pen thin = Line(Solid(90, 0xFFFFFF), line * 0.7), axis = Line(Solid(170, 0xFFFFFF), line * 1.4);
            double half = Size / 2.0;
            for (int k = -(int)(half / step); k <= half / step; k++)
            {
                double x = (k * step + half - u0) * scale, y = (half - k * step - v0) * scale;
                double top = Math.Max(0, -v0 * scale), left = Math.Max(0, -u0 * scale);
                double bottom = Math.Min(h, (Size - v0) * scale), right = Math.Min(w, (Size - u0) * scale);
                if (x >= 0 && x <= w)
                {
                    dc.DrawLine(k == 0 ? axis : thin, new Point(x, top), new Point(x, bottom));
                    GridText(dc, k == 0 ? "0" : Math.Abs(k * step) + (k < 0 ? " W" : " E"), x + 3, top + 2, text);
                }
                if (y >= 0 && y <= h)
                {
                    dc.DrawLine(k == 0 ? axis : thin, new Point(left, y), new Point(right, y));
                    GridText(dc, k == 0 ? "0" : Math.Abs(k * step) + (k < 0 ? " S" : " N"), left + 3, y + 2, text);
                }
            }
        }
        static void GridText(DrawingContext dc, string s, double x, double y, double size)
        {
            FormattedText t = Text(s, size * 0.9, White);
            dc.DrawRectangle(LabelBack, null, new Rect(x - 2, y, t.Width + 4, t.Height));
            dc.DrawText(t, new Point(x, y));
        }

        void DrawLegend(DrawingContext dc, double w, double h, double scale, double text, MapOptions o)
        {
            var rows = new List<Tuple<Brush, string>>();
            if (o.Style == MapStyle.Height)
                foreach (int m in new[] { 200, 150, 100, 60, 20 }) rows.Add(Tuple.Create((Brush)new SolidColorBrush(Rgb(HeightColor(m))), "Height " + m));
            else
                for (int i = 0; i < BiomeNames.Length; i++) rows.Add(Tuple.Create((Brush)new SolidColorBrush(BiomeColor(i, o.Style)), BiomeNames[i]));
            if (o.Water) rows.Add(Tuple.Create(Solid(255, 0x3F7899), "Water"));
            if (o.Roads) { rows.Add(Tuple.Create(Solid(255, 0x4B4A4D), "Paved road")); rows.Add(Tuple.Create(Solid(255, 0xB9A27C), "Gravel road")); }
            if (o.Traders) rows.Add(Tuple.Create(Gold, "Trader"));
            if (o.Players) rows.Add(Tuple.Create(Online, "Player online"));
            if (o.OfflinePlayers) rows.Add(Tuple.Create(Offline, "Player offline"));
            if (o.Claims) { rows.Add(Tuple.Create(Solid(255, 0x2F8FE0), "Land claim")); rows.Add(Tuple.Create(Bed, "Bedroll")); }

            var things = new[] { "Zombie", "Animal", "Vehicle", "Airdrop or backpack" };
            for (int i = 0; i < things.Length; i++) if (o.Shows((ThingKind)i)) rows.Add(Tuple.Create(ThingBrushes[i], things[i]));

            double rh = text * 1.6, pad = text;
            FormattedText title = Text(Name, text * 1.4, White);
            int bar = new[] { 5000, 2000, 1000, 500, 200, 100, 50, 20, 10 }.FirstOrDefault(b => b * scale <= text * 12);
            FormattedText dist = Text(bar + " blocks", text, White);
            var texts = rows.Select(r => Text(r.Item2, text, White)).ToList();
            double bw = Math.Max(Math.Max(title.Width, bar * scale), texts.Max(t => t.Width) + text * 1.6) + pad * 2;
            double bh = title.Height + rows.Count * rh + (bar > 0 ? text * 2.6 : 0) + pad * 2;
            double x = pad, y = h - bh - pad;
            dc.DrawRoundedRectangle(Solid(225, 0x1B1E22), null, new Rect(x, y, bw, bh), text * 0.4, text * 0.4);
            x += pad; y += pad * 0.7;
            dc.DrawText(title, new Point(x, y));
            y += title.Height + text * 0.4;
            for (int i = 0; i < rows.Count; i++, y += rh)
            {
                dc.DrawRectangle(rows[i].Item1, null, new Rect(x, y + text * 0.2, text, text));
                dc.DrawText(texts[i], new Point(x + text * 1.6, y));
            }
            if (bar == 0) return;
            Pen p = Line(White, Math.Max(1, text / 7));
            y += text * 0.6;
            dc.DrawLine(p, new Point(x, y), new Point(x + bar * scale, y));
            dc.DrawText(dist, new Point(x, y + text * 0.2));
        }

        // ------------------------------------------------ saving a picture
        // Works through the picture in tiles so only the finished image is held in memory.
        public void Export(string path, Rect area, int longSide, MapOptions o, LiveData live, Action<int> progress, CancellationToken cancel)
        {
            double scale = longSide / Math.Max(area.Width, area.Height);
            int w = Math.Max(1, (int)Math.Round(area.Width * scale)), h = Math.Max(1, (int)Math.Round(area.Height * scale));
            double text = Math.Max(11, longSide / 480.0) * o.TextScale;
            var overlay = new DrawingGroup();
            using (DrawingContext dc = overlay.Open()) DrawOverlay(dc, w, h, area.X, area.Y, scale, text, o, live);
            overlay.Freeze();
            var img = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr24, null);
            const int tile = 1024;
            var buf = new byte[tile * tile * 4];
            var rgb = new byte[tile * tile * 3];
            int done = 0, total = ((w + tile - 1) / tile) * ((h + tile - 1) / tile);
            for (int ty = 0; ty < h; ty += tile)
                for (int tx = 0; tx < w; tx += tile)
                {
                    cancel.ThrowIfCancellationRequested();
                    int cw = Math.Min(tile, w - tx), ch = Math.Min(tile, h - ty);
                    RenderBase(buf, cw, ch, area.X + tx / scale, area.Y + ty / scale, 1 / scale, o);
                    BitmapSource ground = BitmapSource.Create(cw, ch, 96, 96, PixelFormats.Bgr32, null, buf, cw * 4);
                    var v = new DrawingVisual();
                    using (DrawingContext dc = v.RenderOpen())
                    {
                        dc.DrawImage(ground, new Rect(0, 0, cw, ch));
                        dc.PushClip(new RectangleGeometry(new Rect(0, 0, cw, ch)));
                        dc.PushTransform(new TranslateTransform(-tx, -ty));
                        dc.DrawDrawing(overlay);
                    }
                    var rt = new RenderTargetBitmap(cw, ch, 96, 96, PixelFormats.Pbgra32);
                    rt.Render(v);
                    rt.CopyPixels(buf, cw * 4, 0);
                    for (int i = 0, a = 0, b = 0; i < cw * ch; i++, a += 4, b += 3) { rgb[b] = buf[a]; rgb[b + 1] = buf[a + 1]; rgb[b + 2] = buf[a + 2]; }
                    img.WritePixels(new Int32Rect(tx, ty, cw, ch), rgb, cw * 3, 0);
                    if (++done % 8 == 0) GC.Collect(); // tile bitmaps hold native memory
                    if (progress != null) progress(done * 90 / total);
                }
            img.Freeze();
            BitmapEncoder enc;
            if (Regex.IsMatch(path, "\\.jpe?g$", RegexOptions.IgnoreCase)) enc = new JpegBitmapEncoder { QualityLevel = 92 };
            else enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(img));
            string part = path + ".partial";
            try
            {
                using (var fs = File.Create(part)) enc.Save(fs);
                cancel.ThrowIfCancellationRequested();
                if (File.Exists(path)) File.Delete(path); // the save dialog already asked about replacing it
                File.Move(part, path);
            }
            finally { if (File.Exists(part)) File.Delete(part); }
            if (progress != null) progress(100);
        }
    }
}
