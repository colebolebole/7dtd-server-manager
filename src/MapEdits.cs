// The user's own changes to a map: renamed places, other icons, hidden places and added markers.
// Kept beside the server in ServerManager\maps, one file per world, so the world's own files are never touched
// (the game sends those to players and checks them).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;

namespace SevenDaysManager
{
    // A change to a place that is part of the world. Empty fields keep the original.
    public class PlaceEdit
    {
        public string Key = "", Name = "", Icon = "", Color = "", Note = "";
        public bool Hidden;
        public bool Empty { get { return Name == "" && Icon == "" && Color == "" && Note == "" && !Hidden; } }
    }

    // A marker the user added. Position is in the game's own coordinates.
    public class MapMarker
    {
        public string Id = "", Name = "", Icon = "pin", Color = "", Note = "";
        public double X, Z;
        public bool Private;   // left out of shared pictures and the visitors' web map
    }

    public static class MapIcons
    {
        // ID, name, and shape on a 24 x 24 grid. WPF and web browsers both read this notation.
        public static readonly string[][] All = {
            new[] { "pin", "Pin", "M12 2A7 7 0 0 0 5 9C5 14 12 22 12 22C12 22 19 14 19 9A7 7 0 0 0 12 2Z M12 6.5A2.5 2.5 0 1 1 12 11.5A2.5 2.5 0 1 1 12 6.5Z" },
            new[] { "dot", "Dot", "M12 5A7 7 0 1 1 12 19A7 7 0 1 1 12 5Z" },
            new[] { "home", "House", "M12 3L2 12H5V21H10V15H14V21H19V12H22Z" },
            new[] { "star", "Star", "M12 2L15 9L22 9.5L16.5 14L18.5 21L12 17L5.5 21L7.5 14L2 9.5L9 9Z" },
            new[] { "flag", "Flag", "M5 2H7V22H5Z M8 3H20L16.5 7.5L20 12H8Z" },
            new[] { "skull", "Skull", "M12 2C6.5 2 3 6 3 11C3 14 4.5 16 7 17V21H17V17C19.5 16 21 14 21 11C21 6 17.5 2 12 2Z M8 9A2 2 0 1 1 8 13A2 2 0 1 1 8 9Z M16 9A2 2 0 1 1 16 13A2 2 0 1 1 16 9Z M12 13.5L13.5 16H10.5Z" },
            new[] { "warning", "Warning", "M12 2L23 21H1Z M11 9H13V15H11Z M11 17H13V19H11Z" },
            new[] { "cross", "Cross", "M5 3L12 10L19 3L21 5L14 12L21 19L19 21L12 14L5 21L3 19L10 12L3 5Z" },
            new[] { "chest", "Chest", "M3 10V7C3 5 4 4 6 4H18C20 4 21 5 21 7V10H14V9H10V10Z M3 12H10V14H14V12H21V20H3Z" },
            new[] { "shop", "Shop", "M7 8V7A5 5 0 0 1 17 7V8H21L20 22H4L3 8Z M9 8H15V7A3 3 0 0 0 9 7Z" },
            new[] { "tools", "Hammer", "M3 5H15L20 9V11H15L13 9H11V22H7V9H3Z" },
            new[] { "mine", "Pickaxe", "M3 9C8 2 16 2 21 9L19 10C16.5 7.5 15 7 13.5 7V22H10.5V7C9 7 7.5 7.5 5 10Z" },
            new[] { "medical", "Medical", "M9 3H15V9H21V15H15V21H9V15H3V9H9Z" },
            new[] { "water", "Water", "M12 2C12 2 5 10 5 15A7 7 0 0 0 19 15C19 10 12 2 12 2Z" },
            new[] { "fire", "Fire", "M13 2C14 7 19 9 19 15A7 7 0 0 1 5 15C5 12 7 10 8 8C9 9.5 9.5 10 10 11C12 9 13 6 13 2Z" },
            new[] { "tree", "Tree", "M12 2L19 10H16L21 17H13.5V22H10.5V17H3L8 10H5Z" },
            new[] { "vehicle", "Vehicle", "M5 6H16L19 11H22V17H20A2.5 2.5 0 0 1 15 17H9A2.5 2.5 0 0 1 4 17H2V11H4Z M6.5 8L5.8 11H10V8Z M12 8V11H16.5L14.8 8Z" } };

        public static readonly string[][] Colors = {
            new[] { "#F2C230", "Yellow" }, new[] { "#F59E42", "Orange" }, new[] { "#F0686C", "Red" }, new[] { "#F08CB8", "Pink" }, new[] { "#C495F2", "Purple" },
            new[] { "#6FB3F2", "Blue" }, new[] { "#4FD1E0", "Cyan" }, new[] { "#4CD07D", "Green" }, new[] { "#FFFFFF", "White" } };
        public const string DefaultColor = "#F2C230";

        public static string Shape(string id) { string[] i = All.FirstOrDefault(x => x[0] == id); return i == null ? null : i[2]; }
    }

    // One world's edits. Never changed after it is made, so any thread can read it.
    public class MapEdits
    {
        public List<PlaceEdit> Places = new List<PlaceEdit>();
        public List<MapMarker> Markers = new List<MapMarker>();
        public long Version;
    }

    public class MapEditStore
    {
        const int MaxMarkers = 1000;
        readonly string dir;
        readonly object gate = new object();
        readonly Dictionary<string, MapEdits> loaded = new Dictionary<string, MapEdits>(StringComparer.OrdinalIgnoreCase);
        public event Action<string> Changed;   // world name; can come from any thread

        public MapEditStore(string dir) { this.dir = dir; }

        string FileOf(string world)
        {
            if (string.IsNullOrEmpty(world) || world.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new UserError("That world's name cannot be used.");
            return Path.Combine(dir, world + ".xml");
        }

        // For drawing. A damaged file shows no edits; changing it is refused, so it is never lost.
        public MapEdits Get(string world)
        {
            try { return Load(world); }
            catch (Exception) { return new MapEdits(); }
        }

        MapEdits Load(string world)
        {
            string f = FileOf(world);
            lock (gate)
            {
                long stamp = File.Exists(f) ? File.GetLastWriteTimeUtc(f).Ticks : 0;
                MapEdits e;
                if (loaded.TryGetValue(world, out e) && e.Version == stamp) return e;
                e = new MapEdits { Version = stamp };
                if (stamp != 0)
                {
                    var d = new XmlDocument();
                    try { using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) d.Load(fs); }
                    catch (XmlException x) { throw new UserError("The file with your map edits is damaged, so it was not changed: " + f + "\n" + x.Message); }
                    foreach (XmlElement p in d.SelectNodes("/map/place"))
                        e.Places.Add(new PlaceEdit { Key = p.GetAttribute("key"), Name = p.GetAttribute("name"), Icon = p.GetAttribute("icon"), Color = p.GetAttribute("color"), Note = p.GetAttribute("note"), Hidden = p.GetAttribute("hidden") == "true" });
                    foreach (XmlElement m in d.SelectNodes("/map/marker"))
                        e.Markers.Add(new MapMarker { Id = m.GetAttribute("id"), Name = m.GetAttribute("name"), Icon = m.GetAttribute("icon"), Color = m.GetAttribute("color"), Note = m.GetAttribute("note"),
                            X = Num(m.GetAttribute("x")), Z = Num(m.GetAttribute("z")), Private = m.GetAttribute("private") == "true" });
                }
                loaded[world] = e;
                return e;
            }
        }
        static double Num(string s) { double d; return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : 0; }

        void Change(string world, Action<MapEdits> change)
        {
            lock (gate)
            {
                MapEdits old = Load(world), e = new MapEdits { Places = old.Places.ToList(), Markers = old.Markers.ToList() };
                change(e);
                var d = new XmlDocument();
                XmlElement root = d.CreateElement("map");
                d.AppendChild(root);
                foreach (PlaceEdit p in e.Places.Where(p => !p.Empty))
                    Add(root, "place", "key", p.Key, "name", p.Name, "icon", p.Icon, "color", p.Color, "note", p.Note, "hidden", p.Hidden ? "true" : "");
                foreach (MapMarker m in e.Markers)
                    Add(root, "marker", "id", m.Id, "x", m.X.ToString("0.#", CultureInfo.InvariantCulture), "z", m.Z.ToString("0.#", CultureInfo.InvariantCulture),
                        "name", m.Name, "icon", m.Icon, "color", m.Color, "note", m.Note, "private", m.Private ? "true" : "");
                Directory.CreateDirectory(dir);
                TextFile.Write(FileOf(world), d.OuterXml.Replace("><", ">\r\n<"), false);
                loaded.Remove(world);
                // Two quick saves can get the same time stamp; make sure the version always moves on.
                if (File.GetLastWriteTimeUtc(FileOf(world)).Ticks <= old.Version) File.SetLastWriteTimeUtc(FileOf(world), new DateTime(old.Version, DateTimeKind.Utc).AddMilliseconds(10));
            }
            Action<string> h = Changed;
            if (h != null) h(world);
        }
        static void Add(XmlElement root, string kind, params string[] a)
        {
            XmlElement e = root.OwnerDocument.CreateElement(kind);
            for (int i = 0; i < a.Length; i += 2) if (a[i + 1] != "") e.SetAttribute(a[i], a[i + 1]);
            root.AppendChild(e);
        }

        static string Clean(string s, int max, string what)
        {
            s = Regex.Replace(s ?? "", "[\\p{C}\\s]+", " ").Trim();
            if (s.Length > max) throw new UserError("Keep the " + what + " to " + max + " characters.");
            return s;
        }
        static string CheckIcon(string s) { if (string.IsNullOrEmpty(s)) return ""; if (MapIcons.Shape(s) == null) throw new UserError("Pick one of the listed icons."); return s; }
        static string CheckColor(string s) { if (string.IsNullOrEmpty(s)) return ""; if (!MapIcons.Colors.Any(c => c[0] == s)) throw new UserError("Pick one of the listed colors."); return s; }

        // Replaces any earlier change to the same place. An empty change gives the original back.
        public void SavePlace(string world, PlaceEdit p)
        {
            if (string.IsNullOrEmpty(p.Key) || p.Key.Length > 200) throw new UserError("That place is not on this map.");
            var n = new PlaceEdit { Key = Clean(p.Key, 200, "key"), Name = Clean(p.Name, 60, "name"), Icon = CheckIcon(p.Icon), Color = CheckColor(p.Color), Note = Clean(p.Note, 300, "note"), Hidden = p.Hidden };
            Change(world, e => { e.Places.RemoveAll(x => x.Key == n.Key); if (!n.Empty) e.Places.Add(n); });
        }
        public void UnhideAll(string world)
        {
            Change(world, e => e.Places = e.Places.Select(p => new PlaceEdit { Key = p.Key, Name = p.Name, Icon = p.Icon, Color = p.Color, Note = p.Note }).ToList());
        }

        // Adds a marker, or changes the one with the same ID. Returns its ID.
        public string SaveMarker(string world, MapMarker m, int worldSize)
        {
            double half = worldSize / 2.0;
            if (!(Math.Abs(m.X) <= half && Math.Abs(m.Z) <= half)) throw new UserError("That spot is outside the map.");
            var n = new MapMarker { Id = m.Id, X = m.X, Z = m.Z, Name = Clean(m.Name, 60, "name"), Icon = CheckIcon(m.Icon), Color = CheckColor(m.Color), Note = Clean(m.Note, 300, "note"), Private = m.Private };
            if (n.Name == "") throw new UserError("Give the marker a name.");
            if (n.Icon == "") n.Icon = "pin";
            Change(world, e =>
            {
                if (string.IsNullOrEmpty(n.Id))
                {
                    if (e.Markers.Count >= MaxMarkers) throw new UserError("This map already has " + MaxMarkers + " markers.");
                    n.Id = Guid.NewGuid().ToString("N").Substring(0, 12);
                    e.Markers.Add(n);
                    return;
                }
                int at = e.Markers.FindIndex(x => x.Id == n.Id);
                if (at < 0) throw new UserError("That marker has been deleted.");
                e.Markers[at] = n;
            });
            return n.Id;
        }
        public void DeleteMarker(string world, string id) { Change(world, e => e.Markers.RemoveAll(x => x.Id == id)); }

        // Keeps the edits with a world that gets a new name.
        public void Rename(string from, string to)
        {
            lock (gate)
            {
                string a = FileOf(from), b = FileOf(to);
                if (!File.Exists(a)) return;
                if (File.Exists(b)) File.Delete(b); // left over from a world that no longer exists
                File.Move(a, b);
                loaded.Remove(from); loaded.Remove(to);
            }
        }
    }
}
