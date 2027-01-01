using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SevenDaysManager
{
    // The Web tab, and what the web pages can ask for. Requests arrive on their own threads;
    // anything that touches the window or the server goes through OnUi.
    public partial class Ui
    {
        const int WebPortDefault = 8090;
        WebServer web;
        WebAccounts accounts;
        string accountsFile, webMapAccess;
        bool webPeople;
        readonly List<string> webLines = new List<string>();
        long webLineEnd;             // number of the line after the last one
        List<string[]> facts = new List<string[]>();
        List<string> issues = new List<string>();
        DateTime webMapUntil;        // someone has the web map open until about then
        DateTime webPanelUntil;
        List<Thing> webThings = new List<Thing>();
        string webClock = "";

        T OnUi<T>(Func<T> f) { return Window.Dispatcher.Invoke(f); }
        void OnUi(Action a) { Window.Dispatcher.Invoke(a); }
        void OnUiWait(Func<Task> f) { Window.Dispatcher.Invoke(f).GetAwaiter().GetResult(); }

        // ------------------------------------------------ the Web tab
        void SetUpWeb(string dataDir)
        {
            accountsFile = System.IO.Path.Combine(dataDir, "web-users.xml");
            accounts = new WebAccounts(accountsFile);
            web = new WebServer(Serve) { UploadLimit = UploadLimit };
            webMapAccess = settings.Get("webMap", "users"); webPeople = settings.GetBool("webPeople");
            El<CheckBox>("WebOn").IsChecked = settings.GetBool("webOn");
            El<TextBox>("WebPort").Text = settings.GetInt("webPort", WebPortDefault).ToString();
            El<ComboBox>("WebMap").SelectedIndex = Math.Max(0, Array.IndexOf(MapAccess, webMapAccess));
            El<CheckBox>("WebPeople").IsChecked = webPeople;
            Click("SaveWebBtn", SaveWeb);
            Click("OpenWebBtn", () => Process.Start("http://localhost:" + web.Port + "/" + (accounts.NeedsSetup ? "#code=" + accounts.SetupCode : "")));
            Click("FirewallBtn", OpenFirewall);
            Click("ResetUsersBtn", () =>
            {
                if (!Ask("Remove every web account? Everyone is signed out, and the next person to open the page with the new setup code makes the first account.")) return;
                WebAccounts.Remove(accountsFile);
                accounts = new WebAccounts(accountsFile);
                Note("Removed all web accounts"); ShowWeb();
            });
            Window.Closed += (s, e) => web.Dispose();
            if (server.Remote)
            {
                foreach (string b in new[] { "SaveWebBtn", "OpenWebBtn", "FirewallBtn", "ResetUsersBtn" }) El<Button>(b).IsEnabled = false;
                El<TextBlock>("WebStatus").Text = "Open the app on the server PC to run the web panel.";
                return;
            }
            TryWeb();
            ShowWeb();
        }

        // Turns the panel on if it should be, and keeps trying while something else has the port.
        void TryWeb()
        {
            if (server.Remote || web.On || !settings.GetBool("webOn") || DateTime.Now < nextWebTry) return;
            nextWebTry = DateTime.Now.AddSeconds(5);
            int port = settings.GetInt("webPort", WebPortDefault);
            try
            {
                web.Start(port);
                if (webProblem != null) Note("Web panel is on, port " + port);
                webProblem = null;
            }
            catch (UserError)
            {
                string was = webProblem;
                using (Process p = server.FindProcess())
                    webProblem = "Port " + port + " is in use. " + (p != null ? "If an older version of this app started the game server, the game server is holding it: restart the game server once." : "Close the program using it, or pick another port.") + " The panel turns on by itself when the port is free.";
                if (was == null) Note("Web panel is off: port " + port + " is in use");
            }
            ShowWeb();
        }
        DateTime nextWebTry;
        static readonly string[] MapAccess = { "users", "network", "everyone" };
        string webProblem, webShown;

        void SaveWeb()
        {
            int port;
            bool on = El<CheckBox>("WebOn").IsChecked == true;
            if (!int.TryParse(El<TextBox>("WebPort").Text.Trim(), out port) || port < 1024 || port > 65535) throw new UserError("The port must be a number from 1024 to 65535.");
            string access = MapAccess[El<ComboBox>("WebMap").SelectedIndex];
            bool people = El<CheckBox>("WebPeople").IsChecked == true;
            if (access == "everyone" && webMapAccess != "everyone" && !Ask("Let anyone who can reach this port see the map without signing in?"
                + (people ? " They will also see where players are and where they live." : "") + "\n\nPeople outside your network still need the port forwarded on your router. They can only see the map: signing in from outside is refused.")) return;
            if (!on || web.Port != port) web.Stop();
            webProblem = null; webMapAccess = access; webPeople = people;
            settings.Set("webOn", on ? "true" : "false"); settings.Set("webPort", port.ToString()); settings.Set("webMap", access); settings.Set("webPeople", people ? "true" : "false");
            // Saved first, so a busy port only delays the panel. The status line says what is in the way.
            nextWebTry = DateTime.MinValue;
            TryWeb();
            if (webProblem == null) Note(on ? "Web panel is on, port " + port : "Web panel is off");
            ShowWeb();
        }

        void ShowWeb()
        {
            if (server.Remote) return;
            bool setup = accounts.NeedsSetup;
            List<WebUser> users = accounts.List();
            string status = webProblem != null ? "Off. " + webProblem : web.On ? "On" : "Off";
            string key = status + web.Port + setup + accounts.SetupCode + users.Count;
            if (key == webShown) return;
            webShown = key;
            El<TextBlock>("WebStatus").Text = status;
            El<Button>("OpenWebBtn").IsEnabled = El<Button>("FirewallBtn").IsEnabled = web.On;
            El<Border>("WebSetup").Visibility = web.On && setup ? Visibility.Visible : Visibility.Collapsed;
            El<TextBox>("WebCode").Text = accounts.SetupCode.Insert(4, "-");
            El<StackPanel>("WebWhere").Visibility = web.On ? Visibility.Visible : Visibility.Collapsed;
            El<TextBox>("WebAddresses").Text = web.On ? string.Join("\r\n", Addresses().Select(a => "http://" + a + ":" + web.Port + "/")) : "";
            El<TextBlock>("WebUsers").Text = accounts.Problem ?? (setup ? "No accounts yet." : "Accounts: " + string.Join(", ", users.Select(u => u.Name + " (" + u.Role + ")")) + ". An Admin can add and change users on the web page.");
            El<Button>("ResetUsersBtn").IsEnabled = !setup;
        }

        static List<string> Addresses()
        {
            var r = new List<string> { Environment.MachineName.ToLowerInvariant() };
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count))
                r.AddRange(n.GetIPProperties().UnicastAddresses.Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && WebServer.IsLocal(a) && !a.ToString().StartsWith("169.254.")).Select(a => a.ToString()));
            return r;
        }

        // Windows blocks other PCs until the port is allowed, and only an administrator can do that.
        internal static string FirewallCommand(int port, bool internet)
        {
            const string rule = "7DTD Server Manager web panel";
            return "/c netsh advfirewall firewall delete rule name=\"" + rule + "\" >nul & netsh advfirewall firewall add rule name=\"" + rule + "\" dir=in action=allow protocol=TCP localport=" + port
                + (internet ? "" : " remoteip=LocalSubnet,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,100.64.0.0/10");
        }
        void OpenFirewall()
        {
            if (!Ask("Allow other PCs to reach port " + web.Port + " through Windows Firewall?\n\nWindows will ask for administrator approval.")) return;
            var si = new ProcessStartInfo("cmd.exe", FirewallCommand(web.Port, webMapAccess == "everyone")) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
            try
            {
                using (Process p = Process.Start(si))
                {
                    if (!p.WaitForExit(20000) || p.ExitCode != 0) throw new UserError("Windows did not accept the firewall rule.");
                }
            }
            catch (System.ComponentModel.Win32Exception) { throw new UserError("Nothing was changed, because Windows did not get administrator approval."); }
            Note("Allowed port " + web.Port + " through Windows Firewall");
            Info("Done. Other PCs on your network can now open the panel.");
        }

        // ------------------------------------------------ answering requests
        static readonly Dictionary<string, string[]> Files = new Dictionary<string, string[]> {
            { "/", new[] { "index.html", "text/html; charset=utf-8" } }, { "/map", new[] { "map.html", "text/html; charset=utf-8" } },
            { "/app.js", new[] { "app.js", "text/javascript; charset=utf-8" } }, { "/map.js", new[] { "map.js", "text/javascript; charset=utf-8" } },
            { "/visitor.js", new[] { "visitor.js", "text/javascript; charset=utf-8" } }, { "/style.css", new[] { "style.css", "text/css; charset=utf-8" } } };

        string CookieName { get { return "panel_" + web.Port; } }
        WebReply SignedIn(string token)
        {
            WebReply r = WebReply.Json(new { ok = true });
            r.Cookie = CookieName + "=" + token + "; Path=/; HttpOnly; SameSite=Strict";
            return r;
        }
        static void Need(WebUser u, Role least)
        {
            if (u == null) throw new WebError(401, "Sign in first.");
            if (u.Role < least) throw new WebError(403, "Your account is not allowed to do that.");
        }

        // Only an Admin may send a mod, because mods run code on this PC. Checked before the file is accepted.
        long UploadLimit(WebCall c)
        {
            if (c.Method != "POST" || c.Path != "/api/mods/install") return 0;
            if (!WebServer.IsLocal(c.From) || c.Header("X-Panel") != "1") throw new WebError(403, "That request did not come from the panel.");
            Need(accounts.Who(c.Cookie(CookieName)), Role.Admin);
            server.RequireStopped("install mods");
            OnUi(() => NotBusy());
            return 4L * 1024 * 1024 * 1024;
        }
        void InstallMod(WebUser user, WebCall c)
        {
            string name = Regex.Replace(Regex.Replace(c.Arg("name"), "\\.zip$", "", RegexOptions.IgnoreCase), "[^\\w .()+-]", "_").Trim(' ', '.');
            if (name == "" || name.Length > 80) name = "New mod";
            List<string> made = null;
            OnUiWait(() => Busy("Installing mod", async () => { made = await Task.Run(() => server.InstallMod(c.Upload, name)); LoadMods(); }));
            WebNote(user.Name, "installed " + string.Join(", ", made));
        }

        WebReply Serve(WebCall c)
        {
            bool near = WebServer.IsLocal(c.From), mapOpen = webMapAccess == "everyone" || near && webMapAccess == "network";
            bool post = c.Method == "POST";
            // From outside the network there is only the map, and only if that is switched on. The connection is not
            // encrypted, so passwords are not accepted over the internet.
            if (!near && (!mapOpen || post)) return WebReply.Error(403, "The panel can only be used from the server's own network.");
            if (!near && c.Path == "/") return new WebReply { Status = 302, Redirect = "/map" };
            // Other websites cannot send this header, so they cannot act as someone who is signed in here.
            if (post && c.Header("X-Panel") != "1") return WebReply.Error(403, "That request did not come from the panel.");
            string token = c.Cookie(CookieName);
            WebUser user = near ? accounts.Who(token) : null;

            string[] file;
            if (!post && Files.TryGetValue(c.Path, out file))
            {
                if (c.Path == "/map" && !mapOpen && user == null) return new WebReply { Status = 302, Redirect = "/" };
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("web." + file[0]))
                using (var m = new MemoryStream()) { s.CopyTo(m); return new WebReply { Type = file[1], Body = m.ToArray() }; }
            }

            switch ((post ? "POST " : "") + c.Path)
            {
                case "/api/me":
                    return WebReply.Json(new { user = user == null ? null : user.Name, role = user == null ? 0 : (int)user.Role, setup = near && accounts.NeedsSetup, map = mapOpen || user != null, near = near });
                case "POST /api/setup": string first = accounts.SetUp(c.From, c["code"], c["name"], c["password"]); WebNote(c["name"].Trim(), "made the first web account"); return SignedIn(first);
                case "POST /api/login": return SignedIn(accounts.SignIn(c.From, c["name"], c["password"]));
                case "POST /api/logout":
                    accounts.SignOut(token);
                    return new WebReply { Body = new byte[] { 123, 125 }, Cookie = CookieName + "=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0" };
                case "/api/map/info": if (!mapOpen) Need(user, Role.Moderator); return MapInfo(user);
                case "/api/map/live": if (!mapOpen) Need(user, Role.Moderator); return MapLive(user != null);
                case "/map.jpg": if (!mapOpen) Need(user, Role.Moderator); return MapPicture(c.Arg("v"));
            }

            Need(user, Role.Moderator);
            switch ((post ? "POST " : "") + c.Path)
            {
                case "/api/state": return State(user, c.Arg("since"));
                case "/api/access": return Access(user);
                case "POST /api/do": Do(user, c); return WebReply.Json(new { ok = true });
                case "POST /api/map/edit": EditMap(user, c); return WebReply.Json(new { ok = true });
                case "POST /api/password": accounts.ChangeOwn(c.From, user.Name, c["old"], c["password"], token); WebNote(user.Name, "changed their web password"); return WebReply.Json(new { ok = true });
                case "/api/config": Need(user, Role.Manager); return Config();
                case "POST /api/config": Need(user, Role.Manager); ChangeConfig(user, c); return WebReply.Json(new { ok = true });
                case "/api/mods": Need(user, Role.Manager);
                    return WebReply.Json(server.Mods().Select(m => new { folder = m.Folder, on = m.Enabled, title = m.Title, version = m.Version ?? "", author = m.Author ?? "", description = m.Description ?? "" }));
                case "POST /api/mods/install": Need(user, Role.Admin); InstallMod(user, c); return WebReply.Json(new { ok = true });
                case "/api/backups": Need(user, Role.Manager);
                    return WebReply.Json(Backups.List(OnUi(() => BackupRoot)).Select(b => new { name = b.Name, kind = b.Kind, size = b.Size, when = b.When.ToString("yyyy-MM-dd HH:mm") }));
                case "/api/users": Need(user, Role.Admin);
                    return WebReply.Json(accounts.List().Select(u => new { name = u.Name, role = (int)u.Role }));
                case "POST /api/users": Need(user, Role.Admin); ChangeUsers(user, c, token); return WebReply.Json(new { ok = true });
            }
            return WebReply.Error(404, "There is nothing here.");
        }

        void WebNote(string who, string what) { Window.Dispatcher.BeginInvoke(new Action(() => { Note(who + " (web) " + what); ShowWeb(); })); }

        WebReply State(WebUser user, string since)
        {
            return OnUi(() =>
            {
                webPanelUntil = DateTime.Now.AddSeconds(10);
                long from;
                if (!long.TryParse(since, out from) || from > webLineEnd) from = 0;
                int skip = (int)Math.Max(0, Math.Max(from - (webLineEnd - webLines.Count), webLines.Count - 1000));
                bool full = user.Role >= Role.Manager;
                return WebReply.Json(new
                {
                    state = El<TextBlock>("StateText").Text, title = Cfg("ServerName"), busy, running, ready = Ready, commands = telnet.Connected, max = Cfg("ServerMaxPlayerCount"),
                    facts, issues, activity = activity.ToArray(),
                    players = players == null ? null : players.Select(p => new { id = p.EntityId, name = p.Name, level = p.Level, ping = p.Ping, deaths = p.Deaths, zombies = p.Zombies, steam = p.PlatformId }).ToArray(),
                    lines = full ? webLines.Skip(skip).ToArray() : new string[0], end = webLineEnd
                });
            });
        }
        // Keeps the newest console lines for the web console.
        void KeepLines(string t)
        {
            foreach (string l in t.Split('\n')) if (l.Trim() != "") { webLines.Add(l.TrimEnd('\r')); webLineEnd++; }
            if (webLines.Count > 2500) webLines.RemoveRange(0, webLines.Count - 2000);
        }

        WebReply Access(WebUser user)
        {
            List<AccessEntry> all = AccessEntry.Load(OnUi(() => AdminFile()));
            return WebReply.Json(new
            {
                bans = all.Where(a => a.Kind == "Banned").Select(a => new { id = a.Id, name = a.Name, detail = a.Detail }),
                admins = user.Role < Role.Manager ? null : all.Where(a => a.Kind == "Admin").Select(a => new { id = a.Id, name = a.Name, level = a.Level })
            });
        }

        // ------------------------------------------------ doing things
        void Do(WebUser user, WebCall c)
        {
            string what = c["action"], who = user.Name;
            switch (what)
            {
                // Moderators
                case "say": string t = Clean(c["text"]); if (t == "") throw new UserError("Type a message first."); OnUi(() => telnet.Send("say \"" + t + "\"")); WebNote(who, "sent message: " + t); return;
                case "save": OnUi(() => telnet.Send("saveworld")); WebNote(who, "saved the world"); return;
                case "kick": OnUi(() => { Player p = WebPlayer(c); KickPlayer(p, c["reason"]); }); WebNote(who, "kicked " + c["name"]); return;
                case "ban":
                    int days;
                    if (!int.TryParse(c["days"], out days) || days < 1) throw new UserError("Enter a whole number of days.");
                    OnUi(() => BanPlayer(WebPlayer(c), days)); WebNote(who, "banned " + c["name"] + " for " + days + " days"); return;
                case "unban":
                    if (!Regex.IsMatch(c["id"], "^\\w+$")) throw new UserError("That ID has unexpected characters. Remove it in serveradmin.xml.");
                    OnUi(() => { telnet.Send("ban remove " + c["id"]); After(who + " (web) unbanned " + c["id"]); }); return;
            }
            Need(user, Role.Manager);
            switch (what)
            {
                case "day": OnUi(() => telnet.Send("settime day")); WebNote(who, "skipped to day"); return;
                case "night": OnUi(() => telnet.Send("settime night")); WebNote(who, "skipped to night"); return;
                case "airdrop": OnUi(() => telnet.Send("spawnairdrop")); WebNote(who, "sent an airdrop"); return;
                case "command":
                    string cmd = c["text"].Trim();
                    if (cmd == "") return;
                    OnUi(() => RunCommand(cmd)); WebNote(who, "used the console: " + cmd); return;
                case "start": OnUi(() => { NotBusy(); StartNow(); }); WebNote(who, "started the server"); return;
                case "stop": Begin(who, "asked to stop the server", () => Stop(false, c["force"] == "true")); return;
                case "restart": Begin(who, "asked to restart the server", () => Restart(false)); return;
                case "backup": OnUi(() => { server.RequireLocal(); if (!Directory.Exists(System.IO.Path.Combine(server.UserDataDir(log), "Saves"))) throw new UserError("There are no saved games yet."); }); Begin(who, "asked for a backup", () => Backup(false)); return;
                case "addAdmin":
                    int level;
                    if (!int.TryParse(c["level"], out level)) level = -1;
                    OnUiWait(() => SetAdmin(c["id"], c["name"], level)); WebNote(who, "made " + (c["name"] == "" ? c["id"] : c["name"]) + " an admin, level " + level); return;
                case "removeAdmin": OnUiWait(() => DropAdmin(c["id"])); WebNote(who, "removed admin " + c["id"]); return;
                case "modOn": case "modOff": case "modDelete":
                    OnUi(() =>
                    {
                        NotBusy();
                        ModInfo m = server.Mods().FirstOrDefault(x => x.Folder == c["folder"] && x.Enabled == (c["on"] == "true"));
                        if (m == null) throw new UserError("That mod is not there any more.");
                        if (what == "modDelete") server.DeleteMod(m, new WindowInteropHelper(Window).Handle); else server.SetModEnabled(m, what == "modOn");
                        LoadMods();
                    });
                    WebNote(who, (what == "modDelete" ? "deleted mod " : what == "modOn" ? "turned on mod " : "turned off mod ") + c["folder"]); return;
            }
            throw new WebError(400, "That is not something the panel can do.");
        }
        void NotBusy() { if (busy) throw new UserError("Wait for this to finish first: " + busyText + "."); }
        Player WebPlayer(WebCall c)
        {
            // Checks the name too, as the game reuses IDs.
            Player p = (players ?? new List<Player>()).FirstOrDefault(x => x.EntityId == c["id"] && x.Name == c["name"]);
            if (p == null) throw new UserError("That player is not online any more.");
            return p;
        }
        // For work that takes longer than a web page should wait. The page sees how it goes from the server's state.
        void Begin(string who, string what, Func<Task> work)
        {
            OnUi(() =>
            {
                NotBusy();
                Note(who + " (web) " + what);
                RunAndNote(work);
            });
        }
        async void RunAndNote(Func<Task> work)
        {
            string problem = null;
            try { await work(); } catch (Exception e) { problem = e.Message; }
            if (problem != null) Note("That did not work: " + problem);
        }

        void ChangeUsers(WebUser user, WebCall c, string token)
        {
            string name = c["name"].Trim();
            int r;
            int.TryParse(c["role"], out r);
            switch (c["action"])
            {
                case "add": accounts.Add(name, c["password"], (Role)r); WebNote(user.Name, "added web user " + name + " (" + (Role)r + ")"); return;
                case "role": accounts.SetRole(name, (Role)r); WebNote(user.Name, "made web user " + name + " a " + (Role)r); return;
                case "password": accounts.SetPassword(name, c["password"], token); WebNote(user.Name, "set a new web password for " + name); return;
                case "delete": accounts.Delete(name); WebNote(user.Name, "deleted web user " + name); return;
            }
            throw new WebError(400, "That is not something the panel can do.");
        }

        // ------------------------------------------------ settings
        static bool Secret(string name) { return name.EndsWith("Password"); }
        WebReply Config()
        {
            return WebReply.Json(server.Config.Load().Select(i =>
            {
                string[] ch;
                if (!Choices.TryGetValue(i.Name, out ch) || !ch.Any(x => x.Split('=')[0] == i.Value)) ch = null;
                // Passwords never leave this PC; the page only learns whether one is set.
                return new { name = i.Name, label = Label(i.Name), value = Secret(i.Name) ? "" : i.Value, secret = Secret(i.Name), set = i.Value != "", note = i.Description,
                    group = Groups.First(g => Regex.IsMatch(i.Name, g[1]))[0], choices = ch == null ? null : ch.Select(x => new[] { x.Split('=')[0], x.Split('=').Last() }) };
            }));
        }
        void ChangeConfig(WebUser user, WebCall c)
        {
            object o;
            c.Json().TryGetValue("changes", out o);
            var sent = o as Dictionary<string, object>;
            if (sent == null || sent.Count == 0) throw new UserError("There is nothing to save.");
            Dictionary<string, string> now = server.Config.Load().GroupBy(i => i.Name).ToDictionary(g => g.Key, g => g.First().Value), ch = sent.ToDictionary(x => x.Key, x => Convert.ToString(x.Value));
            foreach (string k in ch.Keys) if (!now.ContainsKey(k)) throw new UserError("There is no setting named " + k + ".");
            List<string> bad = ch.Select(x => ServerConfig.Validate(x.Key, now[x.Key], x.Value)).Where(x => x != null).ToList();
            if (bad.Count > 0) throw new UserError(string.Join(" ", bad));
            OnUi(() =>
            {
                ApplyConfig(ch, user.Name + " (web) changed settings: ");
                if (Changed().Count == 0) LoadConfig(); // otherwise keep what is being typed in the app
            });
        }

        // ------------------------------------------------ the map
        class WebMapData { public string Key, Version; public WorldMap Map; public byte[] Jpeg; }
        readonly object webMapGate = new object();
        WebMapData webMap;
        string webMapLoading, webMapProblem;
        DateTime webMapRetry, webMapChecked;

        // The world the server uses, drawn once and kept. Null while it is being drawn.
        WebMapData LoadedMap()
        {
            string data = null, world = null;
            OnUi(() => { data = server.UserDataDir(log); world = Worlds.Current(Cfg("GameWorld"), log); });
            lock (webMapGate)
            {
                if (webMap != null && webMap.Map.Name.Equals(world, StringComparison.OrdinalIgnoreCase) && DateTime.Now < webMapChecked.AddSeconds(30)) return webMap;
                if (webMapLoading != null) return null;
                WorldFolder f = WorldMap.Find(server.Dir, data).FirstOrDefault(w => w.Name.Equals(world, StringComparison.OrdinalIgnoreCase));
                if (f == null) throw new UserError("The server has not made its world yet. Start it once, then look again.");
                string key = f.Path + "|" + File.GetLastWriteTimeUtc(System.IO.Path.Combine(f.Path, "dtm.raw")).Ticks;
                webMapChecked = DateTime.Now;
                if (webMap != null && webMap.Key == key) return webMap;
                if (webMapProblem != null && DateTime.Now < webMapRetry) throw new UserError(webMapProblem);
                webMap = null; webMapProblem = null; webMapLoading = key;
                Task.Run(() =>
                {
                    WebMapData d = null;
                    string problem = null;
                    try { d = Draw(f.Path, server.Dir, data); d.Key = key; d.Version = key.GetHashCode().ToString("x"); }
                    catch (Exception e) { problem = "Could not load this world: " + e.Message; }
                    lock (webMapGate) { webMap = d; webMapProblem = problem; webMapRetry = DateTime.Now.AddSeconds(30); webMapLoading = null; }
                    GC.Collect();
                });
                return null;
            }
        }

        static WebMapData Draw(string path, string serverDir, string data)
        {
            WorldMap m = WorldMap.Load(path, serverDir, data);
            int px = Math.Min(m.Size, 4096), rows = 256;
            double step = (double)m.Size / px;
            var all = new byte[px * px * 4];
            var strip = new byte[px * rows * 4];
            var o = new MapOptions();
            for (int y = 0; y < px; y += rows)
            {
                int h = Math.Min(rows, px - y);
                m.RenderBase(strip, px, h, 0, y * step, step, o);
                Buffer.BlockCopy(strip, 0, all, y * px * 4, px * h * 4);
            }
            m.DropGround();
            var enc = new JpegBitmapEncoder { QualityLevel = 88 };
            enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(px, px, 96, 96, PixelFormats.Bgr32, null, all, px * 4)));
            using (var s = new MemoryStream()) { enc.Save(s); return new WebMapData { Map = m, Jpeg = s.ToArray() }; }
        }

        WebReply MapPicture(string version)
        {
            WebMapData d = LoadedMap();
            if (d == null || d.Version != version) return WebReply.Error(404, "The map has changed. Reload the page.");
            return new WebReply { Type = "image/jpeg", Body = d.Jpeg, Keep = true };
        }

        WebReply MapInfo(WebUser user)
        {
            bool signedIn = user != null;
            WebMapData d = LoadedMap();
            if (d == null) return WebReply.Json(new { loading = true });
            MapEdits e = edits.Get(d.Map.Name);
            var places = new List<object>();
            lock (d)
            {
                d.Map.Apply(e);
                foreach (Poi p in d.Map.Pois)
                {
                    // Visitors are not told that something was hidden or renamed.
                    if (!signedIn && p.Hidden) continue;
                    var r = new Dictionary<string, object> { { "name", p.Name }, { "u", p.U }, { "v", p.V }, { "w", p.W }, { "h", p.H } };
                    if (p.Tier > 0) r["tier"] = p.Tier;
                    if (p.Trader) r["trader"] = true;
                    if (p.Filler && !p.Edited) r["filler"] = true;
                    if (p.Icon != "") { r["icon"] = p.Icon; r["color"] = p.Color; }
                    if (p.Note != "") r["note"] = p.Note;
                    if (p.Edited && (p.Name != p.Original || p.Icon != "")) r["named"] = true;
                    if (signedIn) { r["key"] = p.Key; if (p.Edited) r["original"] = p.Original; if (p.Hidden) r["hidden"] = true; }
                    places.Add(r);
                }
            }
            return WebReply.Json(new
            {
                world = d.Map.Name, size = d.Map.Size, picture = d.Version, edits = e.Version.ToString(), places,
                markers = e.Markers.Where(m => signedIn || !m.Private).Select(m => { Point q = d.Map.ToMap(m.X, m.Z); return new { id = m.Id, name = m.Name, icon = m.Icon, color = m.Color, note = m.Note, secret = m.Private, u = q.X, v = q.Y }; }),
                icons = MapIcons.All, colors = MapIcons.Colors, people = signedIn || webPeople, edit = signedIn, mark = signedIn && user.Role >= Role.Admin
            });
        }

        WebReply MapLive(bool signedIn)
        {
            WebMapData d = LoadedMap();
            if (d == null) return WebReply.Json(new { loading = true });
            string version = edits.Get(d.Map.Name).Version.ToString();
            if (!signedIn && !webPeople) return WebReply.Json(new { picture = d.Version, edits = version });
            string save = null;
            List<Player> on = null;
            List<Thing> things = null;
            int size = 41;
            string clock = null;
            OnUi(() =>
            {
                webMapUntil = DateTime.Now.AddSeconds(15);
                save = System.IO.Path.Combine(server.UserDataDir(log), "Saves", d.Map.Name, Cfg("GameName"), "players.xml");
                on = players; things = telnet.Connected ? webThings : new List<Thing>(); clock = telnet.Connected ? webClock : "";
                if (!int.TryParse(Cfg("LandClaimSize"), out size)) size = 41;
            });
            LiveData l = d.Map.ReadSave(save, on, size);
            return WebReply.Json(new
            {
                picture = d.Version, edits = version, clock, claimSize = size,
                players = l.Players.Select(p => new { name = p.Name, online = p.Online, u = p.U, v = p.V }),
                claims = l.Claims.Select(x => new { owner = x.Owner, bed = x.Bed, u = x.U, v = x.V }),
                things = things.Select(t => { Point q = d.Map.ToMap(t.X, t.Z); return new { kind = (int)t.Kind, u = q.X, v = q.Y }; })
            });
        }

        void EditMap(WebUser user, WebCall c)
        {
            WebMapData d = LoadedMap();
            if (d == null || d.Map.Name != c["world"]) throw new UserError("The server has changed to another world. Reload the page.");
            string world = d.Map.Name;
            // Only Admins may add, change, move or delete markers.
            if (c["action"] == "marker" || c["action"] == "deleteMarker") Need(user, Role.Admin);
            switch (c["action"])
            {
                case "marker":
                    Point g = d.Map.ToGame(new Point(Number(c["u"]), Number(c["v"])));
                    edits.SaveMarker(world, new MapMarker { Id = c["id"], X = g.X, Z = g.Y, Name = c["name"], Icon = c["icon"], Color = c["color"], Note = c["note"], Private = c["secret"] == "true" }, d.Map.Size);
                    WebNote(user.Name, "saved map marker " + c["name"]); return;
                case "deleteMarker": edits.DeleteMarker(world, c["id"]); WebNote(user.Name, "deleted a map marker"); return;
                case "place":
                    Poi p = d.Map.Pois.FirstOrDefault(x => x.Key == c["key"]);
                    if (p == null) throw new UserError("That place is not on this map.");
                    string name = c["name"].Trim();
                    edits.SavePlace(world, new PlaceEdit { Key = p.Key, Name = name == p.Original ? "" : name, Icon = c["icon"], Color = c["icon"] == "" ? "" : c["color"], Note = c["note"], Hidden = c["hidden"] == "true" });
                    WebNote(user.Name, "changed " + p.Original + " on the map"); return;
            }
            throw new WebError(400, "That is not something the panel can do.");
        }
        static double Number(string s)
        {
            double d;
            if (!double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) throw new WebError(400, "That spot could not be read.");
            return d;
        }
    }
}
