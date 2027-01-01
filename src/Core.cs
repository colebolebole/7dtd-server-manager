// Server control logic. No UI code here, so the tests can use it directly.
// Written for the C# 5 compiler that ships with Windows, so there is nothing to install.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;

namespace SevenDaysManager
{
    public class UserError : Exception { public UserError(string m) : base(m) { } }

    // ------------------------------------------------------------ text files
    public static class TextFile
    {
        public static string Read(string path, out bool bom)
        {
            byte[] b = File.ReadAllBytes(path);
            bom = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
            return new UTF8Encoding(false, true).GetString(b, bom ? 3 : 0, b.Length - (bom ? 3 : 0));
        }

        // Writes beside the target and swaps, so a failure cannot leave half a file.
        public static void Write(string path, string text, bool bom)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(bom));
            try { File.Replace(tmp, path, null); }
            catch (Exception)
            {
                if (File.Exists(path)) File.Copy(tmp, path, true); else File.Move(tmp, path);
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
    }

    // ------------------------------------------------------------ serverconfig.xml
    public class ConfigItem
    {
        public string Name;
        public string Value;
        public string Description;
    }

    public class ServerConfig
    {
        // Comments are matched first so commented-out properties are skipped.
        static readonly Regex Token = new Regex(
            "<!--.*?-->|<property\\s+name\\s*=\\s*\"(?<n>[^\"]*)\"\\s+value\\s*=\\s*\"(?<v>[^\"]*)\"\\s*/>",
            RegexOptions.Singleline);
        readonly string path;
        public ServerConfig(string path) { this.path = path; }

        public List<ConfigItem> Load()
        {
            bool bom;
            string text = TextFile.Read(path, out bom);
            var items = new List<ConfigItem>();
            int lastEnd = -1;
            foreach (Match m in Token.Matches(text))
            {
                if (m.Groups["n"].Success)
                {
                    items.Add(new ConfigItem { Name = m.Groups["n"].Value, Value = Decode(m.Groups["v"].Value), Description = "" });
                    lastEnd = m.Index + m.Length;
                }
                else if (lastEnd >= 0)
                {
                    string between = text.Substring(lastEnd, m.Index - lastEnd);
                    if (between.Trim().Length == 0 && between.IndexOf('\n') < 0)
                        items[items.Count - 1].Description =
                            Regex.Replace(m.Value.Substring(4, m.Length - 7), "\\s+", " ").Trim();
                    lastEnd = -1;
                }
            }
            return items;
        }

        public string Get(string name)
        {
            ConfigItem i = Load().FirstOrDefault(x => x.Name == name);
            return i == null ? null : i.Value;
        }

        // Changes only the named values; everything else stays byte for byte.
        public void Save(Dictionary<string, string> changes)
        {
            bool bom;
            string text = TextFile.Read(path, out bom);
            var left = new HashSet<string>(changes.Keys);
            string result = Token.Replace(text, m =>
            {
                string name = m.Groups["n"].Value;
                if (!m.Groups["n"].Success || !changes.ContainsKey(name)) return m.Value;
                left.Remove(name);
                Group v = m.Groups["v"];
                int at = v.Index - m.Index;
                return m.Value.Substring(0, at) + Encode(changes[name]) + m.Value.Substring(at + v.Length);
            });
            if (left.Count > 0) throw new UserError("Not found in serverconfig.xml: " + string.Join(", ", left));
            new XmlDocument().LoadXml(result);
            TextFile.Write(path, result, bom);
        }

        static string Encode(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;")
                    .Replace("\r", "").Replace("\n", " ");
        }
        static string Decode(string s) { return System.Net.WebUtility.HtmlDecode(s); }

        // Returns null if fine, otherwise what is wrong.
        public static string Validate(string name, string oldValue, string value)
        {
            if (Regex.IsMatch(name, "(Password|Name|Seed|Description|Text|URL|Url|Code)$")) return null;
            int n;
            if (oldValue == "true" || oldValue == "false")
                return value == "true" || value == "false" ? null : name + " must be true or false.";
            if (int.TryParse(oldValue, out n))
            {
                if (!int.TryParse(value.Trim(), out n)) return name + " must be a whole number.";
                if (name.EndsWith("Port") && (n < 1 || n > 65535)) return name + " must be between 1 and 65535.";
            }
            return null;
        }
    }

    // ------------------------------------------------------------ log reading
    public class LogInfo
    {
        public string Path;
        public bool Ready, CleanExit, EpicFailure;
        public string UserDataDir, Version, LastError, Fps, Heap, World;
    }

    public static class Logs
    {
        public static string Newest(string serverDir)
        {
            return Directory.GetFiles(serverDir, "output_log*.txt")
                .OrderByDescending(f => System.IO.Path.GetFileName(f), StringComparer.Ordinal).FirstOrDefault();
        }

        public static string ReadFrom(string path, ref long pos, int maxBytes)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length < pos) pos = 0;
                if (fs.Length - pos > maxBytes) pos = fs.Length - maxBytes;
                fs.Seek(pos, SeekOrigin.Begin);
                var buf = new byte[fs.Length - pos];
                int got = 0, r;
                while (got < buf.Length && (r = fs.Read(buf, got, buf.Length - got)) > 0) got += r;
                // Stop at the last full line; the rest is read next time.
                int end = Array.LastIndexOf(buf, (byte)'\n', got - 1 < 0 ? 0 : got - 1) + 1;
                if (got == 0) end = 0;
                pos += end;
                return Encoding.UTF8.GetString(buf, 0, end);
            }
        }

        public static void Scan(string text, LogInfo info)
        {
            foreach (string raw in text.Split('\n'))
            {
                string l = raw.TrimEnd('\r');
                if (l.Contains(" INF StartGame done")) info.Ready = true;
                else if (l.Contains("OnApplicationQuit")) info.CleanExit = true;
                else if (l.Contains("NoLoginTicket") || l.Contains("AuthInvalidToken")) info.EpicFailure = true;
                Match m = Regex.Match(l, "UserGameDataDir: (.+)$");
                if (m.Success) info.UserDataDir = m.Groups[1].Value.Trim();
                m = Regex.Match(l, "INF Version: (.+?) Compatibility");
                if (m.Success) info.Version = m.Groups[1].Value;
                m = Regex.Match(l, "INF createWorld: ([^,]+),");
                if (m.Success) info.World = m.Groups[1].Value.Trim();
                m = Regex.Match(l, "INF Time: .*?FPS: ([\\d.,]+).*?Heap: ([\\d.,]+ ?MB)");
                if (m.Success) { info.Fps = m.Groups[1].Value; info.Heap = m.Groups[2].Value; }
                m = Regex.Match(l, "^\\S+ \\S+ (?:ERR|EXC) (.+)$");
                if (m.Success && !m.Groups[1].Value.StartsWith("====") && !l.Contains("E_XBL_NOT_INITIALIZED"))
                    info.LastError = m.Groups[1].Value;
            }
        }

        // Lines that are normal on a server without a GPU, or made by this app's own polling.
        public static bool IsNoise(string l)
        {
            return l.Trim().Length == 0 || l.Contains(": Shader ") || l.StartsWith("Fallback handler could not load")
                || Regex.IsMatch(l, "Executing command '(lp|le|gettime)' (by|from) Telnet")
                || Regex.IsMatch(l, "INF Telnet (connection|thread)");
        }
    }

    // ------------------------------------------------------------ telnet
    public class TelnetClient : IDisposable
    {
        readonly object sendLock = new object();
        readonly object captureLock = new object();
        TcpClient tcp;
        NetworkStream stream;
        List<string> capture;
        Regex captureEnd;
        ManualResetEvent captureDone;
        volatile bool connected;
        public event Action<string> Line;
        public bool Connected { get { return connected; } }

        public void Connect(int port, string password)
        {
            Close();
            var c = new TcpClient();
            try
            {
                IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000)) throw new UserError("The server's command port is not answering.");
                c.EndConnect(ar);
                NetworkStream s = c.GetStream();
                s.WriteTimeout = 5000;
                s.ReadTimeout = 5000;
                var seen = new StringBuilder();
                var buf = new byte[4096];
                bool sent = false;
                while (seen.ToString().IndexOf("Press 'help'", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    int n = s.Read(buf, 0, buf.Length);
                    if (n == 0) throw new UserError("The server closed the command connection. Check TelnetPassword.");
                    seen.Append(Encoding.UTF8.GetString(buf, 0, n));
                    string t = seen.ToString();
                    if (t.IndexOf("incorrect", StringComparison.OrdinalIgnoreCase) >= 0)
                        throw new UserError("The server rejected TelnetPassword. If you changed it, restart the server.");
                    if (!sent && t.IndexOf("enter password", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        byte[] pw = Encoding.UTF8.GetBytes((password ?? "") + "\r\n");
                        s.Write(pw, 0, pw.Length);
                        sent = true;
                    }
                }
                s.ReadTimeout = Timeout.Infinite;
                tcp = c; stream = s; connected = true;
                var th = new Thread(() => ReadLoop(c, s));
                th.IsBackground = true;
                th.Start();
            }
            catch (UserError) { c.Close(); throw; }
            catch (Exception e) { c.Close(); throw new UserError("Could not reach the server's command port: " + e.Message); }
        }

        void ReadLoop(TcpClient c, NetworkStream s)
        {
            try
            {
                using (var r = new StreamReader(s, Encoding.UTF8))
                {
                    string l;
                    while ((l = r.ReadLine()) != null)
                    {
                        l = l.Replace("\0", "");
                        bool taken = false;
                        lock (captureLock)
                        {
                            if (capture != null && !IsLogLine(l))
                            {
                                capture.Add(l);
                                taken = true;
                                if (captureEnd.IsMatch(l)) { captureDone.Set(); capture = null; }
                            }
                        }
                        Action<string> h = Line;
                        if (!taken && h != null) h(l);
                    }
                }
            }
            catch (Exception) { }
            if (tcp == c) connected = false;
        }

        public static bool IsLogLine(string l) { return Regex.IsMatch(l, "^\\d{4}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\d "); }

        public void Send(string command)
        {
            command = command.Replace("\r", " ").Replace("\n", " ");
            lock (sendLock)
            {
                if (!connected) throw new UserError("Not connected to the server yet. It accepts commands once it has started.");
                byte[] b = Encoding.UTF8.GetBytes(command + "\r\n");
                try { stream.Write(b, 0, b.Length); }
                catch (Exception e) { connected = false; throw new UserError("Lost the connection to the server: " + e.Message); }
            }
        }

        // Sends a command and returns its output up to the line matching 'end'. Null on timeout.
        public List<string> Query(string command, Regex end, int timeoutMs)
        {
            var list = new List<string>();
            using (var done = new ManualResetEvent(false))
            {
                lock (captureLock)
                {
                    if (capture != null) return null;
                    capture = list; captureEnd = end; captureDone = done;
                }
                try
                {
                    Send(command);
                    return done.WaitOne(timeoutMs) ? list : null;
                }
                finally { lock (captureLock) { if (capture == list) capture = null; } }
            }
        }

        public void Close()
        {
            connected = false;
            if (tcp != null) tcp.Close();
            tcp = null;
        }
        public void Dispose() { Close(); }
    }

    // ------------------------------------------------------------ players
    public class Player
    {
        public string EntityId { get; set; }
        public string Name { get; set; }
        public string Level { get; set; }
        public string Ping { get; set; }
        public string Deaths { get; set; }
        public string Zombies { get; set; }
        public string PlatformId { get; set; }
        public double X, Z;
        public bool HasPosition;

        public static readonly Regex ListEnd = new Regex("^Total of \\d+ in the game");
        static string Field(string l, string key)
        {
            Match m = Regex.Match(l, ".*, " + key + "=([^,]*)");
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }
        public static List<Player> Parse(IEnumerable<string> lines)
        {
            var r = new List<Player>();
            foreach (string l in lines)
            {
                // Names can contain commas, so take everything up to ", pos=(".
                Match m = Regex.Match(l, "^\\s*\\d+\\. id=(\\d+), (.*), pos=\\(");
                if (!m.Success) continue;
                Match at = Regex.Match(l, ".*, pos=\\(([-\\d.]+), [-\\d.]+, ([-\\d.]+)\\)");
                double x = 0, z = 0;
                bool has = at.Success && double.TryParse(at.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                    && double.TryParse(at.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out z);
                r.Add(new Player
                {
                    X = x, Z = z, HasPosition = has,
                    EntityId = m.Groups[1].Value, Name = m.Groups[2].Value, Level = Field(l, "level"), Ping = Field(l, "ping"),
                    Deaths = Field(l, "deaths"), Zombies = Field(l, "zombies"), PlatformId = Field(l, "pltfmid")
                });
            }
            return r;
        }
    }

    public class AccessEntry
    {
        public string Kind { get; set; }
        public string Id { get; set; }
        public string Name { get; set; }
        public string Detail { get; set; }
        public string Level { get; set; }

        public static List<AccessEntry> Load(string path)
        {
            var r = new List<AccessEntry>();
            if (!File.Exists(path)) return r;
            var d = new XmlDocument();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) d.Load(fs);
            foreach (XmlElement e in d.SelectNodes("//users/user"))
                r.Add(new AccessEntry { Kind = "Admin", Id = Id0(e), Name = e.GetAttribute("name"), Level = e.GetAttribute("permission_level") });
            foreach (XmlElement e in d.SelectNodes("//blacklist/blacklisted"))
                r.Add(new AccessEntry { Kind = "Banned", Id = Id0(e), Name = e.GetAttribute("name"),
                    Detail = ("Until " + e.GetAttribute("unbandate") + "  " + e.GetAttribute("reason")).Trim() });
            return r;
        }
        static string Id0(XmlElement e) { return e.GetAttribute("platform") + "_" + e.GetAttribute("userid"); }
    }

    // Changes serveradmin.xml directly, for when the server is off.
    public static class AdminList
    {
        const long SteamBase = 76561197960265728;

        // Accepts a steamID64, a profile link, STEAM_0:1:234 or [U:1:469].
        public static string SteamId(string s)
        {
            s = s.Trim();
            Match m = Regex.Match(s, "^\\[?U:1:(\\d{1,10})\\]?$", RegexOptions.IgnoreCase);
            if (m.Success) return (SteamBase + long.Parse(m.Groups[1].Value)).ToString();
            m = Regex.Match(s, "^STEAM_[01]:([01]):(\\d{1,10})$", RegexOptions.IgnoreCase);
            if (m.Success) return (SteamBase + long.Parse(m.Groups[2].Value) * 2 + long.Parse(m.Groups[1].Value)).ToString();
            m = Regex.Match(s, "^(?:(?:https?://)?(?:www\\.)?steamcommunity\\.com/profiles/|Steam_)?(7656119\\d{10})/?$", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            if (Regex.IsMatch(s, "steamcommunity\\.com/id/", RegexOptions.IgnoreCase))
                throw new UserError("That link uses a custom name, which does not contain the Steam ID. In Steam, open the player's Account details to find it, or use a site that looks it up.");
            throw new UserError("That is not a Steam ID. It should be 17 digits starting with 7656119.");
        }

        public static void Backup(string file, string backupRoot)
        {
            if (!File.Exists(file)) return;
            string d = System.IO.Path.Combine(backupRoot, "admins");
            Directory.CreateDirectory(d);
            File.Copy(file, System.IO.Path.Combine(d, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture) + ".xml"), true);
        }

        static XmlDocument Open(string file)
        {
            // The game fills a new file with its default command permissions, so let it make that file itself.
            if (!File.Exists(file)) throw new UserError("The server has not made its admin list yet. Start it once, then add admins.");
            var d = new XmlDocument();
            d.PreserveWhitespace = true;
            try { d.Load(file); } catch (XmlException e) { throw new UserError("The admin list has a mistake in it, so it was not changed: " + e.Message); }
            return d;
        }
        static XmlElement Find(XmlDocument d, string id)
        {
            return d.SelectNodes("/*/users/user").Cast<XmlElement>().FirstOrDefault(e =>
                (e.GetAttribute("platform") + "_" + e.GetAttribute("userid")).Equals(id, StringComparison.OrdinalIgnoreCase));
        }

        // Adds an admin, or changes the level and name of one already there.
        public static void Add(string file, string id, string name, int level)
        {
            XmlDocument d = Open(file);
            XmlElement e = Find(d, id);
            if (e == null)
            {
                var users = d.SelectSingleNode("/*/users") as XmlElement;
                if (users == null) { users = d.CreateElement("users"); d.DocumentElement.PrependChild(users); d.DocumentElement.InsertBefore(d.CreateWhitespace("\r\n  "), users); }
                e = d.CreateElement("user");
                int at = id.IndexOf('_');
                e.SetAttribute("platform", id.Substring(0, at)); e.SetAttribute("userid", id.Substring(at + 1));
                XmlNode last = users.LastChild;
                if (last != null && last.NodeType == XmlNodeType.Whitespace) users.RemoveChild(last);
                users.AppendChild(d.CreateWhitespace("\r\n    ")); users.AppendChild(e); users.AppendChild(d.CreateWhitespace("\r\n  "));
            }
            if (name != "" || !e.HasAttribute("name")) e.SetAttribute("name", name);
            e.SetAttribute("permission_level", level.ToString());
            Save(d, file);
        }

        public static void Remove(string file, string id)
        {
            XmlDocument d = Open(file);
            XmlElement e = Find(d, id);
            if (e == null) return;
            XmlNode before = e.PreviousSibling;
            if (before != null && before.NodeType == XmlNodeType.Whitespace) e.ParentNode.RemoveChild(before);
            e.ParentNode.RemoveChild(e);
            Save(d, file);
        }

        static void Save(XmlDocument d, string file)
        {
            byte[] head = File.ReadAllBytes(file).Take(3).ToArray();
            TextFile.Write(file, d.OuterXml, head.SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        }
    }

    // ------------------------------------------------------------ mods
    public class ModInfo
    {
        public bool Enabled { get; set; }
        public string Folder { get; set; }
        public string Title { get; set; }
        public string Version { get; set; }
        public string Author { get; set; }
        public string Description { get; set; }
        public string State { get { return Enabled ? "On" : "Off"; } }
        public string FullPath;
    }

    // ------------------------------------------------------------ the server
    public class GameServer
    {
        public const string ExeName = "7DaysToDieServer";
        public readonly string Dir;
        public readonly bool Remote;
        public GameServer(string dir)
        {
            Dir = System.IO.Path.GetFullPath(dir).TrimEnd('\\');
            Remote = IsNetworkPath(Dir);
        }
        public string ConfigPath { get { return System.IO.Path.Combine(Dir, "serverconfig.xml"); } }
        public string PlatformPath { get { return System.IO.Path.Combine(Dir, "platform.cfg"); } }
        public string ModsDir { get { return System.IO.Path.Combine(Dir, "Mods"); } }
        public string ModsOffDir { get { return System.IO.Path.Combine(Dir, "Mods_Disabled"); } }
        public ServerConfig Config { get { return new ServerConfig(ConfigPath); } }

        public static bool IsServerDir(string d)
        {
            return !string.IsNullOrEmpty(d) && File.Exists(System.IO.Path.Combine(d, ExeName + ".exe"))
                && File.Exists(System.IO.Path.Combine(d, "serverconfig.xml"));
        }
        public static bool IsNetworkPath(string p)
        {
            if (p.StartsWith("\\\\")) return true;
            try { return new DriveInfo(p.Substring(0, 1)).DriveType == DriveType.Network; }
            catch (Exception) { return false; }
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

        static string ImagePath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int n = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        // The world builder runs the same program, so its process IDs are kept here to tell the two apart.
        static readonly HashSet<int> builders = new HashSet<int>();
        public static Process StartBuilder(ProcessStartInfo si) { lock (builders) { Process p = Process.Start(si); builders.Add(p.Id); return p; } }
        public static void ForgetBuilder(int pid) { lock (builders) builders.Remove(pid); }
        static bool IsBuilder(int pid) { lock (builders) return builders.Contains(pid); }

        // Only ever returns the process started from this server's own folder.
        public Process FindProcess()
        {
            if (Remote) return null;
            string want = System.IO.Path.Combine(Dir, ExeName + ".exe");
            Process found = null;
            foreach (Process p in Process.GetProcessesByName(ExeName))
            {
                if (found == null && !IsBuilder(p.Id) && string.Equals(ImagePath(p.Id), want, StringComparison.OrdinalIgnoreCase)) found = p;
                else p.Dispose();
            }
            return found;
        }

        public void RequireLocal()
        {
            if (Remote) throw new UserError("This only works on the server PC itself. Open the app there from the server's own folder.");
        }
        public void RequireStopped(string what)
        {
            RequireLocal();
            using (Process p = FindProcess()) if (p != null) throw new UserError("Stop the server before you " + what + ".");
        }

        // Same launch as startdedicated.bat.
        public string Start()
        {
            RequireStopped("start it again");
            File.WriteAllText(System.IO.Path.Combine(Dir, "steam_appid.txt"), "251570");
            string log = System.IO.Path.Combine(Dir, "output_log_dedi__" + DateTime.Now.ToString("yyyy-MM-dd__HH-mm-ss", CultureInfo.InvariantCulture) + ".txt");
            var si = new ProcessStartInfo(System.IO.Path.Combine(Dir, ExeName + ".exe"),
                "-logfile \"" + log + "\" -quit -batchmode -nographics -configfile=serverconfig.xml -dedicated");
            si.WorkingDirectory = Dir;
            si.UseShellExecute = false;
            si.EnvironmentVariables["SteamAppId"] = "251570";
            si.EnvironmentVariables["SteamGameId"] = "251570";
            using (Process.Start(si)) { }
            return log;
        }

        // ---- Epic sign-in
        public bool EpicOn()
        {
            bool bom;
            Match m = Regex.Match(TextFile.Read(PlatformPath, out bom), "(?mi)^crossplatform=([^\\r\\n]*)");
            return m.Success && m.Groups[1].Value.Trim().Equals("EOS", StringComparison.OrdinalIgnoreCase);
        }
        public void SetEpic(bool on, string backupRoot)
        {
            BackupConfigs(backupRoot);
            bool bom;
            string t = TextFile.Read(PlatformPath, out bom);
            t = SetLine(t, "crossplatform", on ? "EOS" : "NONE");
            t = SetLine(t, "serverplatforms", on ? "Steam,XBL,PSN,LAN," : "Steam,LAN");
            var ch = new Dictionary<string, string>();
            ch["EACEnabled"] = on ? "true" : "false";
            if (!on) ch["ServerAllowCrossplay"] = "false";
            Config.Save(ch);
            TextFile.Write(PlatformPath, t, bom);
        }
        static string SetLine(string t, string key, string val)
        {
            var r = new Regex("(?mi)^" + key + "=[^\\r\\n]*");
            if (r.IsMatch(t)) return r.Replace(t, key + "=" + val, 1);
            return t.TrimEnd('\r', '\n') + "\r\n" + key + "=" + val + "\r\n";
        }

        public string BackupConfigs(string backupRoot)
        {
            string d = System.IO.Path.Combine(backupRoot, "configs", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(d);
            File.Copy(ConfigPath, System.IO.Path.Combine(d, "serverconfig.xml"), true);
            if (File.Exists(PlatformPath)) File.Copy(PlatformPath, System.IO.Path.Combine(d, "platform.cfg"), true);
            return d;
        }

        // Puts saved values back into the current files, for after a game update has reset them.
        // Settings the new version no longer has are skipped; new ones keep their defaults.
        public int RestoreConfigValues(string backupDir)
        {
            var now = Config.Load().ToDictionary(i => i.Name, i => i.Value);
            var ch = new Dictionary<string, string>();
            foreach (ConfigItem i in new ServerConfig(System.IO.Path.Combine(backupDir, "serverconfig.xml")).Load())
                if (now.ContainsKey(i.Name) && now[i.Name] != i.Value) ch[i.Name] = i.Value;
            if (ch.Count > 0) Config.Save(ch);
            string p = System.IO.Path.Combine(backupDir, "platform.cfg");
            if (File.Exists(p)) File.Copy(p, PlatformPath, true);
            return ch.Count;
        }

        // ---- save data location
        public string UserDataDir(LogInfo log)
        {
            RequireLocal();
            string cfg = Config.Get("UserDataFolder");
            if (!string.IsNullOrEmpty(cfg)) return System.IO.Path.IsPathRooted(cfg) ? cfg : System.IO.Path.Combine(Dir, cfg);
            if (log != null && !string.IsNullOrEmpty(log.UserDataDir)) return log.UserDataDir;
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "7DaysToDie");
        }

        // ---- mods
        public List<ModInfo> Mods()
        {
            var r = new List<ModInfo>();
            foreach (string root in new[] { ModsDir, ModsOffDir })
            {
                if (!Directory.Exists(root)) continue;
                foreach (string d in Directory.GetDirectories(root))
                {
                    var m = new ModInfo { Enabled = root == ModsDir, Folder = System.IO.Path.GetFileName(d), FullPath = d, Description = "" };
                    m.Title = m.Folder;
                    string f = System.IO.Path.Combine(d, "ModInfo.xml");
                    if (!File.Exists(f)) m.Description = "No ModInfo.xml in this folder, so the game will not load it.";
                    else
                        try
                        {
                            var x = new XmlDocument();
                            x.Load(f);
                            m.Title = Val(x, "DisplayName") ?? Val(x, "Name") ?? m.Folder;
                            m.Version = Val(x, "Version"); m.Author = Val(x, "Author"); m.Description = Val(x, "Description");
                        }
                        catch (XmlException e) { m.Description = "ModInfo.xml is broken: " + e.Message; }
                    r.Add(m);
                }
            }
            return r.OrderBy(m => m.Folder, StringComparer.OrdinalIgnoreCase).ToList();
        }
        static string Val(XmlDocument x, string tag)
        {
            var e = x.SelectSingleNode("//" + tag) as XmlElement;
            return e == null || e.GetAttribute("value").Length == 0 ? null : e.GetAttribute("value");
        }
        public void SetModEnabled(ModInfo m, bool on)
        {
            RequireStopped("change mods");
            string root = on ? ModsDir : ModsOffDir;
            Directory.CreateDirectory(root);
            string to = System.IO.Path.Combine(root, m.Folder);
            if (Directory.Exists(to)) throw new UserError("There is already a folder named " + m.Folder + " in " + root + ".");
            Directory.Move(m.FullPath, to);
        }

        public void DeleteMod(ModInfo m, IntPtr owner)
        {
            RequireStopped("delete mods");
            string root = System.IO.Path.GetDirectoryName(m.FullPath);
            if (!root.Equals(ModsDir, StringComparison.OrdinalIgnoreCase) && !root.Equals(ModsOffDir, StringComparison.OrdinalIgnoreCase)) throw new UserError("That folder is not one of this server's mods.");
            if (!Directory.Exists(m.FullPath)) throw new UserError("That mod is already gone.");
            RecycleBin.Send(m.FullPath, owner);
        }

        // Installs every mod in the zip (each folder holding a ModInfo.xml). Never overwrites.
        public List<string> InstallMod(string zip) { return InstallMod(zip, System.IO.Path.GetFileNameWithoutExtension(zip)); }

        // 'name' is for a mod that is not in a folder of its own inside the zip.
        public List<string> InstallMod(string zip, string name)
        {
            RequireStopped("install mods");
            string tmp = System.IO.Path.Combine(Dir, "mod-install-" + Guid.NewGuid().ToString("N"));
            try
            {
                try { Zips.Extract(zip, tmp, ""); }
                catch (InvalidDataException) { throw new UserError("That file is not a zip, or it is damaged."); }
                var roots = Directory.GetFiles(tmp, "ModInfo.xml", SearchOption.AllDirectories)
                    .Select(f => System.IO.Path.GetDirectoryName(f)).ToList();
                roots = roots.Where(d => !roots.Any(o => o != d && d.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
                if (roots.Count == 0) throw new UserError("That zip has no ModInfo.xml, so it is not a 7 Days to Die mod.");
                var names = roots.Select(d => d == tmp ? name : System.IO.Path.GetFileName(d)).ToList();
                foreach (string n in names)
                    if (names.Count(x => x.Equals(n, StringComparison.OrdinalIgnoreCase)) > 1
                        || Directory.Exists(System.IO.Path.Combine(ModsDir, n)) || Directory.Exists(System.IO.Path.Combine(ModsOffDir, n)))
                        throw new UserError("A mod folder named " + n + " already exists. Remove or rename it first.");
                Directory.CreateDirectory(ModsDir);
                for (int i = 0; i < roots.Count; i++) Directory.Move(roots[i], System.IO.Path.Combine(ModsDir, names[i]));
                return names;
            }
            finally { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); }
        }
    }

    // ------------------------------------------------------------ recycle bin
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

    // ------------------------------------------------------------ zips and backups
    public static class Zips
    {
        // Extracts entries under 'prefix' and refuses paths that would leave the target folder.
        public static void Extract(string zip, string target, string prefix)
        {
            string root = System.IO.Path.GetFullPath(target).TrimEnd('\\') + "\\";
            Directory.CreateDirectory(root);
            using (ZipArchive z = ZipFile.OpenRead(zip))
                foreach (ZipArchiveEntry e in z.Entries)
                {
                    string name = e.FullName.Replace('/', '\\');
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    name = name.Substring(prefix.Length);
                    if (name.Length == 0) continue;
                    string to = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, name));
                    if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new UserError("Unsafe path in zip: " + e.FullName);
                    if (name.EndsWith("\\")) { Directory.CreateDirectory(to); continue; }
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to));
                    e.ExtractToFile(to, false);
                }
        }
    }

    public class BackupFile
    {
        public string Path;
        public string Name { get; set; }
        public DateTime When { get; set; }
        public string Size { get; set; }
        public string Kind { get; set; }
    }

    public static class Backups
    {
        static readonly string[] DataFolders = { "Saves", "GeneratedWorlds" };

        public static string Create(GameServer s, string userData, string root, bool auto)
        {
            s.RequireLocal();
            if (!Directory.Exists(System.IO.Path.Combine(userData, "Saves")))
                throw new UserError("No saved games found in " + userData + ".");
            Directory.CreateDirectory(root);
            string name = (auto ? "auto_" : "manual_") + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + ".zip";
            string final = System.IO.Path.Combine(root, name), part = final + ".partial";
            try
            {
                using (var fs = new FileStream(part, FileMode.Create))
                using (var z = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    foreach (string folder in DataFolders)
                    {
                        string d = System.IO.Path.Combine(userData, folder);
                        if (!Directory.Exists(d)) continue;
                        foreach (string f in Directory.GetFiles(d, "*", SearchOption.AllDirectories))
                            Add(z, f, folder + "/" + f.Substring(d.Length + 1).Replace('\\', '/'));
                    }
                    Add(z, s.ConfigPath, "config/serverconfig.xml");
                    if (File.Exists(s.PlatformPath)) Add(z, s.PlatformPath, "config/platform.cfg");
                }
                File.Move(part, final);
                return final;
            }
            finally { if (File.Exists(part)) File.Delete(part); }
        }
        static void Add(ZipArchive z, string file, string name)
        {
            // The running server keeps some files open, so share access with it.
            FileStream src;
            try { src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (FileNotFoundException) { return; } // temporary file removed meanwhile
            using (src)
            using (Stream dst = z.CreateEntry(name, CompressionLevel.Fastest).Open()) src.CopyTo(dst);
        }

        public static List<BackupFile> List(string root)
        {
            if (!Directory.Exists(root)) return new List<BackupFile>();
            return new DirectoryInfo(root).GetFiles("*.zip").Where(f => f.Name.StartsWith("auto_") || f.Name.StartsWith("manual_"))
                .OrderByDescending(f => f.LastWriteTime)
                .Select(f => new BackupFile { Path = f.FullName, Name = f.Name, When = f.LastWriteTime, Kind = f.Name.StartsWith("auto_") ? "Automatic" : "Manual",
                    Size = (f.Length / 1048576.0).ToString("0.0") + " MB" }).ToList();
        }

        // Removes only this app's own automatic backups, oldest first.
        public static void Prune(string root, int keep)
        {
            foreach (string f in Directory.GetFiles(root, "auto_*.zip").OrderByDescending(f => f, StringComparer.Ordinal).Skip(Math.Max(1, keep)))
                File.Delete(f);
        }

        // Current data is moved aside, never deleted, and put back if anything fails.
        public static List<string> Restore(GameServer s, string userData, string zip)
        {
            s.RequireStopped("restore a backup");
            string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            var inZip = new List<string>();
            using (ZipArchive z = ZipFile.OpenRead(zip))
                foreach (string f in DataFolders)
                    if (z.Entries.Any(e => e.FullName.StartsWith(f + "/"))) inZip.Add(f);
            if (!inZip.Contains("Saves")) throw new UserError("This backup has no saved games in it.");
            var work = System.IO.Path.Combine(userData, "restore-" + stamp);
            var moved = new List<string>();
            var placed = new List<string>();
            try
            {
                foreach (string f in inZip) Zips.Extract(zip, System.IO.Path.Combine(work, f), f + "\\");
                foreach (string f in inZip)
                {
                    string cur = System.IO.Path.Combine(userData, f);
                    if (Directory.Exists(cur)) { Directory.Move(cur, cur + ".before-restore-" + stamp); moved.Add(f); }
                    Directory.Move(System.IO.Path.Combine(work, f), cur);
                    placed.Add(f);
                }
            }
            catch (Exception)
            {
                foreach (string f in moved)
                {
                    string cur = System.IO.Path.Combine(userData, f);
                    if (placed.Contains(f)) Directory.Move(cur, System.IO.Path.Combine(work, f));
                    if (!Directory.Exists(cur)) Directory.Move(cur + ".before-restore-" + stamp, cur);
                }
                throw;
            }
            finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
            return moved.Select(f => System.IO.Path.Combine(userData, f + ".before-restore-" + stamp)).ToList();
        }
    }

    // ------------------------------------------------------------ app settings
    public class AppSettings
    {
        readonly string path;
        readonly Dictionary<string, string> v = new Dictionary<string, string>();
        public AppSettings(string dir)
        {
            path = System.IO.Path.Combine(dir, "settings.txt");
            if (File.Exists(path))
                foreach (string l in File.ReadAllLines(path))
                {
                    int i = l.IndexOf('=');
                    if (i > 0) v[l.Substring(0, i)] = l.Substring(i + 1);
                }
        }
        public string Get(string k, string def) { return v.ContainsKey(k) ? v[k] : def; }
        public int GetInt(string k, int def) { int n; return int.TryParse(Get(k, ""), out n) ? n : def; }
        public bool GetBool(string k) { return Get(k, "") == "true"; }
        public void Set(string k, string val)
        {
            v[k] = val;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            File.WriteAllLines(path, v.Select(p => p.Key + "=" + p.Value).ToArray());
        }
    }
}
