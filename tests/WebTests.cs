// WebTests.exe <work folder>   checks web accounts, the web server itself, and saved map edits
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using SevenDaysManager;

static class WebTests
{
    static int failed, passed;
    static void Check(string name, bool ok) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); }
    static string Error(Action a) { try { a(); return null; } catch (UserError e) { return e.Message; } catch (WebError e) { return e.Status + " " + e.Message; } }

    static string Raw(int port, string request, int waitMs = 5000)
    {
        using (var c = new TcpClient("127.0.0.1", port))
        {
            c.ReceiveTimeout = waitMs;
            byte[] b = Encoding.ASCII.GetBytes(request);
            NetworkStream s = c.GetStream();
            s.Write(b, 0, b.Length);
            var m = new MemoryStream();
            try { s.CopyTo(m); } catch (IOException) { }
            return Encoding.UTF8.GetString(m.ToArray());
        }
    }

    static bool Gone(string f) { for (int i = 0; i < 20 && File.Exists(f); i++) Thread.Sleep(100); return !File.Exists(f); }

    static void Accounts(string work)
    {
        string f = Path.Combine(work, "web-users.xml");
        File.Delete(f);
        IPAddress a = IPAddress.Parse("192.168.1.5"), b = IPAddress.Parse("192.168.1.6"), d = IPAddress.Parse("192.168.1.7");
        var w = new WebAccounts(f);
        Check("setup: needed at first", w.NeedsSetup && w.SetupCode.Length == 8);
        Check("setup: wrong code refused", Error(() => w.SetUp(a, "ABCD-EFGH", "Cole", "long enough")) != null && w.NeedsSetup);
        Check("setup: short password refused", Error(() => w.SetUp(a, w.SetupCode, "Cole", "short")) != null && w.NeedsSetup);
        Check("setup: nobody can sign in or add users before it", Error(() => w.SignIn(b, "", "")) != null && Error(() => w.Add("X1", "long enough", Role.Admin)) != null);
        string code = w.SetupCode, t = w.SetUp(a, code.Insert(4, "-").ToLowerInvariant(), "Cole", "long enough");
        Check("setup: makes an Admin and signs in", w.Who(t).Name == "Cole" && w.Who(t).Role == Role.Admin && !w.NeedsSetup);
        Check("setup: works only once", Error(() => w.SetUp(a, code, "Other", "long enough")) != null && Error(() => w.SetUp(a, w.SetupCode, "Other", "long enough")) != null && w.List().Count == 1);
        Check("accounts: password is not in the file", !File.ReadAllText(f).Contains("long enough"));
        w.Add("Sam", "sams password", Role.Moderator);
        Check("accounts: same name refused, whatever the case", Error(() => w.Add("sam", "another one", Role.Manager)) != null);
        Check("accounts: made-up role and odd names refused", Error(() => w.Add("Zed", "long enough", (Role)9)) != null && Error(() => w.Add("<b>", "long enough", Role.Admin)) != null);
        w = new WebAccounts(f);
        Check("accounts: kept after a restart", w.List().Count == 2 && !w.NeedsSetup && w.Who(t) == null);
        string s = w.SignIn(a, "SAM", "sams password"), s2 = w.SignIn(a, "Sam", "sams password");
        Check("sign in: right password", w.Who(s).Name == "Sam" && w.Who(s).Role == Role.Moderator && s != s2);
        Check("sign in: made-up cookies refused", w.Who("") == null && w.Who(null) == null && w.Who("x") == null);
        w.SetRole("Sam", Role.Manager);
        Check("accounts: role change applies at once", w.Who(s).Role == Role.Manager);
        Check("accounts: own password needs the current one", Error(() => w.ChangeOwn(a, "Sam", "wrong", "new password", s)) != null);
        w.ChangeOwn(a, "Sam", "sams password", "new password", s);
        Check("accounts: new password signs out other devices only", w.Who(s) != null && w.Who(s2) == null && Error(() => w.SignIn(a, "Sam", "sams password")) != null && w.SignIn(a, "Sam", "new password") != null);
        Check("accounts: last Admin stays", Error(() => w.Delete("Cole")) != null && Error(() => w.SetRole("Cole", Role.Manager)) != null);
        w.Delete("Sam");
        Check("accounts: deleted user is out at once", w.Who(s) == null && Error(() => w.SignIn(a, "Sam", "new password")) != null);
        for (int i = 0; i < 5; i++) Error(() => w.SignIn(b, "Cole", "guess"));
        Check("sign in: guessing is stopped, even with the right password", (Error(() => w.SignIn(b, "Cole", "long enough")) ?? "").StartsWith("429"));
        Check("sign in: others are not locked out", w.SignIn(d, "Cole", "long enough") != null);
        File.WriteAllText(f, "<users><user");
        w = new WebAccounts(f);
        Check("accounts: a damaged file does not open setup", !w.NeedsSetup && Error(() => w.SetUp(d, w.SetupCode, "Evil", "long enough")) != null && Error(() => w.SignIn(d, "Cole", "long enough")) == w.Problem);
        File.Delete(f);
    }

    static void Server()
    {
        Check("network: local addresses", new[] { "127.0.0.1", "10.1.2.3", "172.16.0.1", "172.31.9.9", "192.168.0.9", "100.64.0.1" }.All(x => WebServer.IsLocal(IPAddress.Parse(x))));
        Check("network: outside addresses", new[] { "8.8.8.8", "172.32.0.1", "172.15.0.1", "192.169.0.1", "100.128.0.1", "11.0.0.1", "2001:db8::1" }.All(x => !WebServer.IsLocal(IPAddress.Parse(x))));
        WebCall last = null;
        using (var w = new WebServer(c => { last = c; if (c.Path == "/boom") throw new Exception("x"); return WebReply.Json(new { path = c.Path, name = c.Method == "POST" ? c["name"] : "", big = c.Path == "/big" ? new string('x', 100000) : "" }); }))
        {
            w.Start(0);
            int p = w.Port;
            string r = Raw(p, "GET /a?b=c%20d HTTP/1.1\r\nHost: x\r\nCookie: one=1; panel=abc\r\n\r\n");
            Check("server: answers, with safe headers", r.StartsWith("HTTP/1.1 200 OK") && r.Contains("X-Frame-Options: DENY") && r.Contains("script-src 'self'") && r.EndsWith("}"));
            Check("server: reads the address and cookies", last.Path == "/a" && last.Arg("b") == "c d" && last.Cookie("panel") == "abc" && last.Cookie("pane") == "");
            Check("server: reads a form", Raw(p, "POST /p HTTP/1.1\r\nContent-Length: 15\r\n\r\n{\"name\":\"Zo\\u00eb\"}".Replace("15", "19")).Contains("Zo"));
            Check("server: bad JSON refused", Raw(p, "POST /p HTTP/1.1\r\nContent-Length: 3\r\n\r\n{{{").StartsWith("HTTP/1.1 400"));
            Check("server: too big refused", Raw(p, "POST /p HTTP/1.1\r\nContent-Length: 999999999\r\n\r\n").StartsWith("HTTP/1.1 413") && Raw(p, "POST /p HTTP/1.1\r\nContent-Length: -5\r\n\r\n").StartsWith("HTTP/1.1 413"));
            Check("server: endless headers refused", Raw(p, "GET / HTTP/1.1\r\nX: " + new string('a', 16384 - 19)).StartsWith("HTTP/1.1 431"));
            Check("server: nonsense refused", Raw(p, "hello\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw(p, "DELETE / HTTP/1.1\r\n\r\n").StartsWith("HTTP/1.1 405"));
            Check("server: an error does not stop it", Raw(p, "GET /boom HTTP/1.1\r\n\r\n").StartsWith("HTTP/1.1 500") && Raw(p, "GET / HTTP/1.1\r\n\r\n").StartsWith("HTTP/1.1 200"));
            Check("server: compresses", Raw(p, "GET /big HTTP/1.1\r\nAccept-Encoding: gzip\r\n\r\n").Length < 5000);
            string stored = null, kept = null;
            using (var up = new WebServer(c => { stored = c.Upload; kept = c.Upload == null ? null : File.ReadAllText(c.Upload); return WebReply.Json(new { }); }))
            {
                up.UploadLimit = c => { if (c.Path == "/no") throw new WebError(403, "no"); return c.Path == "/up" ? 1000000 : 0; };
                up.Start(0);
                string big = new string('z', 600000);
                Check("upload: stored whole, then removed", Raw(up.Port, "POST /up HTTP/1.1\r\nContent-Length: 600000\r\n\r\n" + big).StartsWith("HTTP/1.1 200") && kept == big && Gone(stored));
                Check("upload: too big, empty or not allowed is refused", Raw(up.Port, "POST /up HTTP/1.1\r\nContent-Length: 1000001\r\n\r\n").StartsWith("HTTP/1.1 413") && Raw(up.Port, "POST /up HTTP/1.1\r\n\r\n").StartsWith("HTTP/1.1 400") && Raw(up.Port, "POST /no HTTP/1.1\r\nContent-Length: 5\r\n\r\n").StartsWith("HTTP/1.1 403"));
                stored = null;
                using (var c = new TcpClient("127.0.0.1", up.Port)) { byte[] b = Encoding.ASCII.GetBytes("POST /up HTTP/1.1\r\nContent-Length: 5000\r\n\r\nabc"); c.GetStream().Write(b, 0, b.Length); Thread.Sleep(300); Check("upload: one at a time", Raw(up.Port, "POST /up HTTP/1.1\r\nContent-Length: 3\r\n\r\nabc").StartsWith("HTTP/1.1 503")); }
                Thread.Sleep(500);
                Check("upload: a cut-off one is dropped and the next works", stored == null && Directory.GetFiles(Path.GetTempPath(), "7dtd-upload-*").Length == 0 && Raw(up.Port, "POST /up HTTP/1.1\r\nContent-Length: 3\r\n\r\nabc").StartsWith("HTTP/1.1 200") && kept == "abc");
                Check("upload: other pages keep the small limit", Raw(up.Port, "POST /x HTTP/1.1\r\nContent-Length: 600000\r\n\r\n").StartsWith("HTTP/1.1 413"));
            }
            var idle = Enumerable.Range(0, 40).Select(i => new TcpClient("127.0.0.1", p)).ToList();
            Thread.Sleep(300);
            foreach (TcpClient c in idle) c.Close();
            Thread.Sleep(500);
            Check("server: recovers from many idle connections", Raw(p, "GET / HTTP/1.1\r\n\r\n").StartsWith("HTTP/1.1 200"));
            using (var second = new WebServer(c => null)) Check("server: port in use is reported", Error(() => second.Start(p)) != null && !second.On);
            var si = new System.Diagnostics.ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { UseShellExecute = false, RedirectStandardOutput = true };
            using (var visitor = new TcpClient("127.0.0.1", p))
            using (System.Diagnostics.Process child = System.Diagnostics.Process.Start(si))
            {
                w.Stop();
                string held = Error(() => { using (var again = new WebServer(c => null)) again.Start(p); });
                Check("server: programs it started do not keep the port", held == null && !child.HasExited);
                child.Kill();
            }
            bool refused = false;
            try { new TcpClient("127.0.0.1", p).Close(); } catch (SocketException) { refused = true; }
            Check("server: stops", refused && !w.On);
        }
    }

    static void Edits(string work)
    {
        string dir = Path.Combine(work, "maps");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        var s = new MapEditStore(dir);
        int changes = 0;
        s.Changed += w => changes++;
        Check("edits: none at first", s.Get("World").Markers.Count == 0 && !Directory.Exists(dir));
        string id = s.SaveMarker("World", new MapMarker { Name = " Our <base> & \"home\"\r\n", Icon = "home", Color = "#4CD07D", X = -12.5, Z = 99, Note = "x", Private = true }, 512);
        long v = s.Get("World").Version;
        s.SavePlace("World", new PlaceEdit { Key = "tower@1,2,3", Name = "HQ", Icon = "star" });
        Check("edits: version moves on with every change", s.Get("World").Version > v && changes == 2);
        MapEdits e = new MapEditStore(dir).Get("World");
        MapMarker m = e.Markers.Single();
        Check("edits: read back the same", m.Name == "Our <base> & \"home\"" && m.X == -12.5 && m.Z == 99 && m.Icon == "home" && m.Color == "#4CD07D" && m.Private && e.Places.Single().Name == "HQ" && e.Places[0].Icon == "star");
        m = new MapMarker { Id = id, Name = "Moved", X = 1, Z = 2 };
        s.SaveMarker("World", m, 512);
        Check("edits: changes a marker in place", s.Get("World").Markers.Single().Name == "Moved" && s.Get("World").Markers[0].Icon == "pin");
        Check("edits: refuses bad markers", new[] { new MapMarker { Name = "" }, new MapMarker { Name = "a", X = 300 }, new MapMarker { Name = "a", X = double.NaN }, new MapMarker { Name = "a", Icon = "nope" }, new MapMarker { Name = "a", Color = "red" }, new MapMarker { Id = "gone", Name = "a" }, new MapMarker { Name = new string('a', 61) } }.All(x => Error(() => s.SaveMarker("World", x, 512)) != null));
        Check("edits: refuses a name that is a path", Error(() => s.SaveMarker("..\\up", new MapMarker { Name = "a" }, 512)) != null);
        s.SavePlace("World", new PlaceEdit { Key = "tower@1,2,3", Name = "HQ", Hidden = true });
        s.UnhideAll("World");
        Check("edits: showing hidden places keeps their names", !s.Get("World").Places.Single().Hidden && s.Get("World").Places[0].Name == "HQ");
        s.SavePlace("World", new PlaceEdit { Key = "tower@1,2,3" });
        s.DeleteMarker("World", id);
        Check("edits: undo and delete", s.Get("World").Places.Count == 0 && s.Get("World").Markers.Count == 0);
        s.SaveMarker("World", new MapMarker { Name = "Stay" }, 512);
        s.Rename("World", "New name");
        Check("edits: follow a renamed world", s.Get("World").Markers.Count == 0 && s.Get("New name").Markers.Single().Name == "Stay");
        File.WriteAllText(Path.Combine(dir, "Bad.xml"), "<map><mark");
        Check("edits: a damaged file is not overwritten", s.Get("Bad").Markers.Count == 0 && Error(() => s.SaveMarker("Bad", new MapMarker { Name = "a" }, 512)) != null && File.ReadAllText(Path.Combine(dir, "Bad.xml")) == "<map><mark");
    }

    static int Main(string[] a)
    {
        Directory.CreateDirectory(a[0]);
        Accounts(a[0]); Server(); Edits(a[0]);
        Console.WriteLine(passed + " passed, " + failed + " failed");
        return failed == 0 ? 0 : 1;
    }
}
