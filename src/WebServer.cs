// A small web server and the accounts for it. Written on plain sockets because the one in Windows needs
// administrator rights to accept other PCs. No UI code here, so the tests can use it directly.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;

namespace SevenDaysManager
{
    // ------------------------------------------------------------ requests and replies
    public class WebError : Exception
    {
        public readonly int Status;
        public WebError(int status, string m) : base(m) { Status = status; }
    }

    public class WebCall
    {
        public string Method, Path;
        public Dictionary<string, string> Query = new Dictionary<string, string>();
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
        public IPAddress From;
        public string Upload;   // temporary file holding a large body; deleted after the reply

        public string Header(string n) { string v; return Headers.TryGetValue(n, out v) ? v : ""; }
        public string Arg(string n) { string v; return Query.TryGetValue(n, out v) ? v : ""; }
        public string Cookie(string n)
        {
            foreach (string c in Header("Cookie").Split(';'))
            {
                int i = c.IndexOf('=');
                if (i > 0 && c.Substring(0, i).Trim() == n) return c.Substring(i + 1).Trim();
            }
            return "";
        }
        Dictionary<string, object> json;
        // A value from the JSON body. Missing ones are "".
        public string this[string n]
        {
            get
            {
                object v;
                if (!Json().TryGetValue(n, out v) || v == null) return "";
                return v is bool ? ((bool)v ? "true" : "false") : Convert.ToString(v, CultureInfo.InvariantCulture);
            }
        }
        public Dictionary<string, object> Json()
        {
            if (json != null) return json;
            try { json = new JavaScriptSerializer { MaxJsonLength = WebServer.MaxBody, RecursionLimit = 8 }.DeserializeObject(Encoding.UTF8.GetString(Body)) as Dictionary<string, object>; }
            catch (Exception) { }
            if (json == null) throw new WebError(400, "That request could not be read.");
            return json;
        }
    }

    public class WebReply
    {
        public int Status = 200;
        public string Type = "application/json; charset=utf-8", Cookie, Redirect;
        public byte[] Body = new byte[0];
        public bool Keep;   // the browser may store it
        public static WebReply Json(object o)
        {
            return new WebReply { Body = Encoding.UTF8.GetBytes(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(o)) };
        }
        public static WebReply Error(int status, string m) { WebReply r = Json(new { error = m }); r.Status = status; return r; }
    }

    // ------------------------------------------------------------ the server
    public class WebServer : IDisposable
    {
        public const int MaxBody = 256 * 1024;
        const int MaxHead = 16 * 1024, MaxOpen = 64, MaxOpenEach = 16;
        readonly Func<WebCall, WebReply> handle;
        readonly Dictionary<IPAddress, int> open = new Dictionary<IPAddress, int>();
        int openAll;
        TcpListener listener;
        public int Port { get; private set; }
        public bool On { get { return listener != null; } }
        // Decides, from the headers alone, whether a request may send a file: the most bytes it may be, or 0 for
        // an ordinary request. Throws to refuse it before anything is stored.
        public Func<WebCall, long> UploadLimit;
        int uploading;

        public WebServer(Func<WebCall, WebReply> handle) { this.handle = handle; }

        // Programs started by this app, such as the game server, would otherwise get a copy of every open socket and
        // keep the port in use after the app has closed.
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(IntPtr h, int mask, int flags);
        static void KeepToThisApp(Socket s) { SetHandleInformation(s.Handle, 1, 0); }

        public void Start(int port)
        {
            Stop();
            var l = new TcpListener(IPAddress.Any, port);
            l.Server.ExclusiveAddressUse = true;
            KeepToThisApp(l.Server);
            try { l.Start(); }
            catch (SocketException) { throw new UserError("Port " + port + " is already in use on this PC. Pick another one."); }
            listener = l; Port = ((IPEndPoint)l.LocalEndpoint).Port;
            new Thread(() => Accept(l)) { IsBackground = true, Name = "Web" }.Start();
        }
        public void Stop() { TcpListener l = listener; listener = null; if (l != null) l.Stop(); }
        public void Dispose() { Stop(); }

        void Accept(TcpListener l)
        {
            while (listener == l)
            {
                TcpClient c;
                try { c = l.AcceptTcpClient(); KeepToThisApp(c.Client); }
                catch (SocketException) { if (listener != l) return; Thread.Sleep(50); continue; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
                IPAddress from = null;
                bool ok = false;
                try
                {
                    from = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
                    // One visitor cannot use up every connection.
                    lock (open)
                    {
                        int n;
                        open.TryGetValue(from, out n);
                        ok = openAll < MaxOpen && n < MaxOpenEach;
                        if (ok) { open[from] = n + 1; openAll++; }
                    }
                    if (!ok) { c.Close(); continue; }
                    new Thread(() => { try { Serve(c, from); } catch (Exception) { } finally { c.Close(); Done(from); } }) { IsBackground = true }.Start();
                }
                catch (Exception) { c.Close(); if (ok) Done(from); }
            }
        }
        void Done(IPAddress from) { lock (open) { openAll--; if (--open[from] == 0) open.Remove(from); } }

        void Serve(TcpClient c, IPAddress from)
        {
            c.ReceiveTimeout = 10000; c.SendTimeout = 30000; c.NoDelay = true;
            NetworkStream s = c.GetStream();
            var call = new WebCall { From = from };
            try { Answer(c, s, call); }
            finally { if (call.Upload != null) { try { File.Delete(call.Upload); } catch (IOException) { } Interlocked.Exchange(ref uploading, 0); } }
        }

        void Answer(TcpClient c, NetworkStream s, WebCall call)
        {
            WebReply r;
            try { if (!Read(s, call)) return; r = handle(call); }
            catch (WebError e) { r = WebReply.Error(e.Status, e.Message); }
            catch (UserError e) { r = WebReply.Error(400, e.Message); }
            catch (IOException) { return; }
            catch (Exception e) { r = WebReply.Error(500, "Something went wrong: " + e.Message); }
            Write(s, r, call);
            // Let the browser read everything before the connection goes away.
            c.Client.Shutdown(SocketShutdown.Send);
            c.ReceiveTimeout = 2000;
            try { var b = new byte[1024]; for (int i = 0; i < 64 && s.Read(b, 0, b.Length) > 0; i++) { } } catch (IOException) { }
        }

        bool Read(NetworkStream s, WebCall c)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(20);
            var buf = new byte[MaxHead];
            int got = 0, head = -1;
            while (head < 0)
            {
                if (got == buf.Length) throw new WebError(431, "That request is too long.");
                if (DateTime.UtcNow > end) return false;
                int n = s.Read(buf, got, buf.Length - got);
                if (n == 0) return false;
                for (int i = Math.Max(3, got); i < got + n; i++)
                    if (buf[i] == 10 && buf[i - 1] == 13 && buf[i - 2] == 10 && buf[i - 3] == 13) { head = i + 1; break; }
                got += n;
            }
            string[] lines = Encoding.ASCII.GetString(buf, 0, head).Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.") || !first[1].StartsWith("/")) throw new WebError(400, "That request could not be read.");
            c.Method = first[0];
            int q = first[1].IndexOf('?');
            c.Path = q < 0 ? first[1] : first[1].Substring(0, q);
            if (q >= 0)
                foreach (string p in first[1].Substring(q + 1).Split('&'))
                {
                    int i = p.IndexOf('=');
                    if (i > 0) c.Query[WebUtility.UrlDecode(p.Substring(0, i))] = WebUtility.UrlDecode(p.Substring(i + 1));
                }
            foreach (string l in lines.Skip(1)) { int i = l.IndexOf(':'); if (i > 0) c.Headers[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim(); }
            if (c.Method != "GET" && c.Method != "POST") throw new WebError(405, "That is not something this page can do.");
            if (c.Header("Transfer-Encoding") != "") throw new WebError(411, "That request could not be read.");
            long size = 0, limit = UploadLimit == null ? 0 : UploadLimit(c);
            if (c.Header("Content-Length") != "" && (!long.TryParse(c.Header("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out size) || size > (limit > 0 ? limit : MaxBody))) throw new WebError(413, limit > 0 ? "That file is too big." : "That request is too big.");
            if (limit > 0) return Store(s, c, buf, head, got - head, size);
            int length = (int)size;
            c.Body = new byte[length];
            int have = Math.Min(length, got - head);
            Buffer.BlockCopy(buf, head, c.Body, 0, have);
            while (have < length)
            {
                if (DateTime.UtcNow > end) return false;
                int n = s.Read(c.Body, have, length - have);
                if (n == 0) return false;
                have += n;
            }
            return true;
        }

        // Writes a large body to a temporary file, one at a time.
        bool Store(NetworkStream s, WebCall c, byte[] buf, int at, int have, long size)
        {
            if (size == 0) throw new WebError(400, "That file is empty.");
            if (Interlocked.CompareExchange(ref uploading, 1, 0) != 0) throw new WebError(503, "Someone else is uploading a file. Try again when that is done.");
            c.Upload = Path.Combine(Path.GetTempPath(), "7dtd-upload-" + Guid.NewGuid().ToString("N") + ".tmp");
            if (new DriveInfo(Path.GetPathRoot(c.Upload)).AvailableFreeSpace < size + 1073741824L) throw new WebError(400, "There is not enough free disk space on the server PC.");
            DateTime end = DateTime.UtcNow.AddHours(2);
            using (var f = new FileStream(c.Upload, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                long done = Math.Min(have, size);
                f.Write(buf, at, (int)done);
                var b = new byte[65536];
                while (done < size)
                {
                    if (DateTime.UtcNow > end) return false;
                    int n = s.Read(b, 0, (int)Math.Min(b.Length, size - done));
                    if (n == 0) return false;
                    f.Write(b, 0, n);
                    done += n;
                }
            }
            return true;
        }

        static readonly Dictionary<int, string> Names = new Dictionary<int, string> { { 200, "OK" }, { 302, "Found" }, { 400, "Bad Request" }, { 401, "Unauthorized" }, { 403, "Forbidden" }, { 404, "Not Found" },
            { 405, "Method Not Allowed" }, { 411, "Length Required" }, { 413, "Payload Too Large" }, { 429, "Too Many Requests" }, { 431, "Request Header Fields Too Large" }, { 500, "Internal Server Error" }, { 503, "Service Unavailable" } };

        static void Write(Stream s, WebReply r, WebCall call)
        {
            byte[] body = r.Body;
            var h = new StringBuilder();
            string name;
            h.Append("HTTP/1.1 " + r.Status + " " + (Names.TryGetValue(r.Status, out name) ? name : "Status") + "\r\n");
            if (body.Length > 1400 && !r.Type.StartsWith("image/") && call != null && call.Header("Accept-Encoding").Contains("gzip"))
            {
                var m = new MemoryStream();
                using (var z = new GZipStream(m, CompressionLevel.Fastest, true)) z.Write(body, 0, body.Length);
                body = m.ToArray();
                h.Append("Content-Encoding: gzip\r\nVary: Accept-Encoding\r\n");
            }
            h.Append("Content-Type: " + r.Type + "\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n");
            h.Append("Cache-Control: " + (r.Keep ? "private, max-age=604800, immutable" : "no-store") + "\r\n");
            h.Append("X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\n");
            h.Append("Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'\r\n");
            if (r.Cookie != null) h.Append("Set-Cookie: " + r.Cookie + "\r\n");
            if (r.Redirect != null) h.Append("Location: " + r.Redirect + "\r\n");
            h.Append("\r\n");
            byte[] hb = Encoding.ASCII.GetBytes(h.ToString());
            s.Write(hb, 0, hb.Length);
            s.Write(body, 0, body.Length);
        }

        // Home and office networks, this PC, and the range Tailscale uses.
        public static bool IsLocal(IPAddress a)
        {
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            if (IPAddress.IsLoopback(a)) return true;
            byte[] b = a.GetAddressBytes();
            if (b.Length != 4) return false;
            return b[0] == 10 || b[0] == 172 && b[1] >= 16 && b[1] < 32 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] >= 64 && b[1] < 128;
        }
    }

    // ------------------------------------------------------------ accounts
    public enum Role { Moderator = 1, Manager = 2, Admin = 3 }

    public class WebUser { public string Name, Hash; public Role Role; }

    public class WebAccounts
    {
        class Session { public string User; public DateTime Ends; }
        class Tries { public int Count; public DateTime Until; }
        const int Rounds = 100000, FreeTries = 5;
        static readonly TimeSpan Stay = TimeSpan.FromHours(12);
        readonly string file;
        readonly object gate = new object(), hashing = new object();
        List<WebUser> users = new List<WebUser>();
        readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
        readonly Dictionary<string, Tries> tries = new Dictionary<string, Tries>();
        string code;
        public readonly string Problem;   // set if the file is damaged; then nobody can sign in

        public WebAccounts(string file)
        {
            this.file = file;
            code = MakeCode();
            if (!File.Exists(file)) return;
            try
            {
                var d = new XmlDocument();
                d.Load(file);
                foreach (XmlElement e in d.SelectNodes("/users/user"))
                    users.Add(new WebUser { Name = e.GetAttribute("name"), Role = (Role)Enum.Parse(typeof(Role), e.GetAttribute("role")), Hash = e.GetAttribute("password") });
                if (!users.Any(u => u.Role == Role.Admin)) throw new InvalidDataException();
            }
            // Not the same as having no accounts: that would let the next visitor set up a new one.
            catch (Exception) { users.Clear(); Problem = "The file with the web accounts is damaged. Use Remove all accounts in the app's Web tab to start again."; }
        }

        public bool NeedsSetup { get { lock (gate) return users.Count == 0 && Problem == null; } }
        // Shown only in the app, so that only someone at the server PC can make the first account.
        public string SetupCode { get { return code; } }
        public List<WebUser> List() { lock (gate) return users.OrderByDescending(u => u.Role).ThenBy(u => u.Name, StringComparer.OrdinalIgnoreCase).ToList(); }

        static string MakeCode()
        {
            const string c = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"; // no look-alikes
            return new string(Random(8).Select(b => c[b % c.Length]).ToArray());
        }
        static byte[] Random(int n) { var b = new byte[n]; using (var r = new RNGCryptoServiceProvider()) r.GetBytes(b); return b; }

        string Hash(string password, byte[] salt, int rounds)
        {
            lock (hashing) // one at a time, so guessing cannot tie up the PC
                using (var k = new Rfc2898DeriveBytes(password, salt, rounds, HashAlgorithmName.SHA256))
                    return rounds + "$" + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(k.GetBytes(32));
        }
        string Hash(string password) { return Hash(password, Random(16), Rounds); }
        bool Matches(string password, string hash)
        {
            string[] p = hash.Split('$');
            return Same(Hash(password, Convert.FromBase64String(p[1]), int.Parse(p[0])), hash);
        }
        static bool Same(string a, string b)
        {
            int d = a.Length ^ b.Length;
            for (int i = 0; i < a.Length && i < b.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        static string CheckName(string n)
        {
            n = (n ?? "").Trim();
            if (!Regex.IsMatch(n, "^[\\p{L}\\p{N}_.\\- ]{2,30}$")) throw new UserError("A user name needs 2 to 30 letters, numbers, spaces, dots, dashes or underscores.");
            return n;
        }
        static void CheckPassword(string p)
        {
            if (p == null || p.Length < 8) throw new UserError("Use a password of at least 8 characters.");
            if (p.Length > 200) throw new UserError("That password is too long.");
        }

        WebUser Find(string name) { return users.FirstOrDefault(u => u.Name.Equals((name ?? "").Trim(), StringComparison.OrdinalIgnoreCase)); }
        WebUser Need(string name) { WebUser u = Find(name); if (u == null) throw new UserError("There is no user with that name."); return u; }

        void Save(List<WebUser> next)
        {
            var d = new XmlDocument();
            XmlElement root = d.CreateElement("users");
            d.AppendChild(root);
            foreach (WebUser u in next)
            {
                XmlElement e = d.CreateElement("user");
                e.SetAttribute("name", u.Name); e.SetAttribute("role", u.Role.ToString()); e.SetAttribute("password", u.Hash);
                root.AppendChild(e);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            TextFile.Write(file, d.OuterXml, false);
            users = next;
        }

        // ---- limits on guessing
        void CheckTries(IPAddress from)
        {
            lock (gate)
            {
                Tries t;
                if (tries.TryGetValue(from.ToString(), out t) && t.Count >= FreeTries && DateTime.UtcNow < t.Until)
                    throw new WebError(429, "Too many wrong tries. Wait a minute and try again.");
            }
        }
        void Missed(IPAddress from)
        {
            lock (gate)
            {
                if (tries.Count > 2000) foreach (string k in tries.Where(x => x.Value.Until < DateTime.UtcNow).Select(x => x.Key).ToList()) tries.Remove(k);
                Tries t;
                if (!tries.TryGetValue(from.ToString(), out t) || DateTime.UtcNow > t.Until.AddMinutes(10)) tries[from.ToString()] = t = new Tries();
                t.Count++; t.Until = DateTime.UtcNow.AddMinutes(1);
            }
        }

        // ---- signing in
        public string SetUp(IPAddress from, string given, string name, string password)
        {
            CheckTries(from);
            if (!NeedsSetup) throw new UserError("This panel already has an account. Sign in instead.");
            if (!Same((given ?? "").Trim().ToUpperInvariant().Replace("-", ""), code)) { Missed(from); throw new UserError("That is not the setup code. It is on the Web tab of the app on the server PC."); }
            name = CheckName(name); CheckPassword(password);
            string h = Hash(password);
            lock (gate)
            {
                if (users.Count > 0) throw new UserError("This panel already has an account. Sign in instead.");
                Save(new List<WebUser> { new WebUser { Name = name, Role = Role.Admin, Hash = h } });
                code = MakeCode();
                return Begin(name);
            }
        }

        public string SignIn(IPAddress from, string name, string password)
        {
            CheckTries(from);
            if (Problem != null) throw new UserError(Problem);
            WebUser u;
            lock (gate) u = Find(name);
            if (password == null || password.Length > 200) password = "";
            // Takes as long for a name that does not exist, so names cannot be found by timing.
            bool ok = Matches(password, u == null ? "100000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=" : u.Hash) && u != null;
            if (!ok) { Missed(from); throw new UserError("Wrong user name or password."); }
            lock (gate)
            {
                if (!users.Contains(u)) throw new UserError("Wrong user name or password."); // changed meanwhile
                tries.Remove(from.ToString());
                return Begin(u.Name);
            }
        }
        string Begin(string name)
        {
            foreach (string k in sessions.Where(s => s.Value.Ends < DateTime.UtcNow).Select(s => s.Key).ToList()) sessions.Remove(k);
            string t = BitConverter.ToString(Random(32)).Replace("-", "");
            sessions[t] = new Session { User = name, Ends = DateTime.UtcNow + Stay };
            return t;
        }
        // The user behind a cookie, or null.
        public WebUser Who(string token)
        {
            lock (gate)
            {
                Session s;
                if (string.IsNullOrEmpty(token) || !sessions.TryGetValue(token, out s)) return null;
                if (s.Ends < DateTime.UtcNow) { sessions.Remove(token); return null; }
                s.Ends = DateTime.UtcNow + Stay;
                return Find(s.User);
            }
        }
        public void SignOut(string token) { lock (gate) sessions.Remove(token ?? ""); }
        void Drop(string name, string except)
        {
            foreach (string k in sessions.Where(s => s.Value.User == name && s.Key != except).Select(s => s.Key).ToList()) sessions.Remove(k);
        }

        // ---- managing users
        public void Add(string name, string password, Role role)
        {
            name = CheckName(name); CheckPassword(password); CheckRole(role);
            string h = Hash(password);
            lock (gate)
            {
                if (users.Count == 0) throw new UserError("Make the first account on the web page.");
                if (Find(name) != null) throw new UserError("There is already a user named " + name + ".");
                if (users.Count >= 100) throw new UserError("There are already 100 users.");
                Save(users.Concat(new[] { new WebUser { Name = name, Role = role, Hash = h } }).ToList());
            }
        }
        static void CheckRole(Role r) { if (!Enum.IsDefined(typeof(Role), r)) throw new UserError("Pick one of the listed roles."); }

        public void SetRole(string name, Role role)
        {
            CheckRole(role);
            lock (gate)
            {
                WebUser u = Need(name);
                if (u.Role == Role.Admin && role != Role.Admin) KeepAnAdmin(u);
                Save(users.Select(x => x == u ? new WebUser { Name = u.Name, Hash = u.Hash, Role = role } : x).ToList());
            }
        }
        // Signs the user out everywhere, apart from the session that asked for it.
        public void SetPassword(string name, string password, string keepToken)
        {
            CheckPassword(password);
            string h = Hash(password);
            lock (gate)
            {
                WebUser u = Need(name);
                Save(users.Select(x => x == u ? new WebUser { Name = u.Name, Hash = h, Role = u.Role } : x).ToList());
                Drop(u.Name, keepToken);
            }
        }
        public void ChangeOwn(IPAddress from, string name, string old, string password, string keepToken)
        {
            CheckTries(from);
            WebUser u;
            lock (gate) u = Need(name);
            if (!Matches(old ?? "", u.Hash)) { Missed(from); throw new UserError("Your current password is not right."); }
            SetPassword(name, password, keepToken);
        }
        public void Delete(string name)
        {
            lock (gate)
            {
                WebUser u = Need(name);
                if (u.Role == Role.Admin) KeepAnAdmin(u);
                Save(users.Where(x => x != u).ToList());
                Drop(u.Name, null);
            }
        }
        void KeepAnAdmin(WebUser u) { if (!users.Any(x => x != u && x.Role == Role.Admin)) throw new UserError("There has to be at least one Admin. Make someone else an Admin first."); }

        // For the app itself, when nobody can sign in any more.
        public static void Remove(string file) { if (File.Exists(file)) File.Delete(file); }
    }
}
