using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

[assembly: AssemblyTitle("7 Days to Die Server Manager")]
[assembly: AssemblyVersion("0.4.2.0")]

namespace SevenDaysManager
{
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            string dir = Arg(args, "--server"), data = Arg(args, "--data"), shots = Arg(args, "--shots");
            if (data == null)
                data = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SevenDaysServerManager");
            var app = new Application();
            app.DispatcherUnhandledException += (s, e) =>
            {
                MessageBox.Show(e.Exception.Message, "7 Days to Die Server Manager", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            var settings = new AppSettings(data);
            if (dir == null) dir = FindServer(settings);
            if (dir == null) return;
            bool first;
            using (var mutex = new Mutex(true, "SevenDaysServerManager_" + dir.ToLowerInvariant().Replace('\\', '_'), out first))
            {
                if (!first) { MessageBox.Show("Server Manager is already open for this server.", "7 Days to Die Server Manager"); return; }
                app.Run(new Ui(new GameServer(dir), settings, shots, Arg(args, "--map-file"), data).Window);
                GC.KeepAlive(mutex);
            }
        }

        static string Arg(string[] a, string name)
        {
            int i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }

        // The server is normally the folder above this app.
        static string FindServer(AppSettings settings)
        {
            string here = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string saved = settings.Get("server", "");
            foreach (string d in new[] { System.IO.Path.GetDirectoryName(here), here, saved,
                @"C:\Program Files (x86)\Steam\steamapps\common\7 Days to Die Dedicated Server" })
                if (GameServer.IsServerDir(d)) return d;
            var dlg = new Microsoft.Win32.OpenFileDialog();
            dlg.Title = "Find 7DaysToDieServer.exe";
            dlg.Filter = "7 Days to Die server|7DaysToDieServer.exe";
            if (dlg.ShowDialog() != true) return null;
            string pick = System.IO.Path.GetDirectoryName(dlg.FileName);
            if (!GameServer.IsServerDir(pick)) { MessageBox.Show("That folder has no serverconfig.xml."); return null; }
            settings.Set("server", pick);
            return pick;
        }
    }

    public partial class Ui
    {
        public readonly Window Window;
        readonly GameServer server;
        readonly AppSettings settings;
        readonly TelnetClient telnet = new TelnetClient();
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        readonly string shots;
        readonly MapTab map;
        readonly MapEditStore edits;

        // What the last check found
        bool ticking, busy, running, wasRunning, expectedStop, restartNeeded, polling;
        string busyText, expectedLog, telnetProblem;
        LogInfo log = new LogInfo();
        long logPos;
        DateTime? startedAt;
        long memory;
        DateTime nextTelnet, nextPlayers, nextClock;
        List<Player> players;
        readonly List<DateTime> crashes = new List<DateTime>();
        readonly List<string> activity = new List<string>();
        string warned5 = "", warned1 = "", restartedOn = "";
        readonly List<string> history = new List<string>();
        int historyAt;

        class Snapshot
        {
            public bool Running; public DateTime? Started; public long Memory; public string Text = ""; public bool NewLog;
            public Dictionary<string, string> Cfg; public bool Epic;
        }
        Snapshot last = new Snapshot { Cfg = new Dictionary<string, string>() };

        T El<T>(string name) where T : class { return (T)Window.FindName(name); }
        void Click(string name, Action a)
        {
            El<Button>(name).Click += (s, e) => { try { a(); } catch (Exception ex) { ShowError(ex); } };
        }
        void ClickAsync(string name, Func<Task> a)
        {
            El<Button>(name).Click += async (s, e) => { try { await a(); } catch (Exception ex) { ShowError(ex); } };
        }

        public Ui(GameServer server, AppSettings settings, string shots, string mapFile, string dataDir)
        {
            this.server = server; this.settings = settings; this.shots = shots;
            edits = new MapEditStore(System.IO.Path.Combine(server.Dir, "ServerManager", "maps"));
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml"))
                Window = (Window)XamlReader.Load(s);

            telnet.Line += l => Window.Dispatcher.BeginInvoke(new Action(() =>
            {
                // Log lines already come from the log file; show only command output here.
                if (!TelnetClient.IsLogLine(l) && l.Trim().Length > 0 && !l.StartsWith("Press 'help'")) AppendConsole(l + "\n");
            }));

            ClickAsync("StartBtn", StartClicked);
            ClickAsync("StopBtn", async () => { if (Ask("Stop the server? Anyone playing will be disconnected. The world is saved first.")) await Stop(true); });
            ClickAsync("RestartBtn", async () => { if (Ask("Restart the server? Anyone playing will be disconnected. The world is saved first.")) await Restart(true); });

            Click("SayBtn", () => { string t = Clean(El<TextBox>("SayBox").Text); if (t != "") { telnet.Send("say \"" + t + "\""); El<TextBox>("SayBox").Clear(); Note("Sent message: " + t); } });
            Click("SaveWorldBtn", () => { telnet.Send("saveworld"); Note("Saved the world"); });
            Click("DayBtn", () => { telnet.Send("settime day"); Note("Skipped to day"); });
            Click("NightBtn", () => { telnet.Send("settime night"); Note("Skipped to night"); });
            Click("AirdropBtn", () => { telnet.Send("spawnairdrop"); Note("Sent an airdrop"); });
            Click("EpicBtn", ToggleEpic);

            Click("SendBtn", SendCommand);
            Click("OpenLogBtn", () => { if (log.Path != null) Process.Start("notepad.exe", "\"" + log.Path + "\""); });
            El<TextBox>("CommandBox").PreviewKeyDown += CommandKey;

            Click("RefreshPlayersBtn", () => { nextPlayers = DateTime.MinValue; LoadAccess(); });
            Click("KickBtn", () => { Player p = Picked(); if (p == null) return; string r = Prompt("Kick " + p.Name, "Reason (shown to the player)", ""); if (r != null) { KickPlayer(p, r); Note("Kicked " + p.Name); } });
            Click("BanBtn", () =>
            {
                Player p = Picked(); if (p == null) return;
                string d = Prompt("Ban " + p.Name, "Days to ban for", "7"); if (d == null) return;
                int n; if (!int.TryParse(d, out n) || n < 1) throw new UserError("Enter a whole number of days.");
                BanPlayer(p, n); Note("Banned " + p.Name + " for " + n + " days");
            });
            Click("AdminBtn", () => { Player p = Picked(); if (p != null && Ask("Give " + p.Name + " full admin rights?")) { telnet.Send("admin add " + p.EntityId + " 0"); After("Made " + p.Name + " an admin"); } });
            Click("UnbanBtn", () =>
            {
                var a = El<DataGrid>("BansGrid").SelectedItem as AccessEntry;
                if (a == null) throw new UserError("Select a ban first.");
                if (!Regex.IsMatch(a.Id, "^\\w+$")) throw new UserError("That ID has unexpected characters. Remove it in serveradmin.xml.");
                if (Ask("Lift the ban on " + (a.Name == "" ? a.Id : a.Name) + "?")) { telnet.Send("ban remove " + a.Id); After("Unbanned " + a.Id); }
            });
            SetUpAdmins();

            Click("SaveCfgBtn", SaveConfig);
            Click("ReloadCfgBtn", LoadConfig);
            El<TextBox>("CfgSearch").TextChanged += (s, e) => FilterConfig();

            Click("RefreshModsBtn", LoadMods);
            Click("OpenModsBtn", () => { Directory.CreateDirectory(server.ModsDir); Process.Start("explorer.exe", "\"" + server.ModsDir + "\""); });
            Click("ToggleModBtn", () =>
            {
                var m = El<DataGrid>("ModsGrid").SelectedItem as ModInfo;
                if (m == null) throw new UserError("Select a mod first.");
                if (m.Enabled && m.Folder == "0_TFP_Harmony" && !Ask("Many other mods need Harmony. Turn it off anyway?")) return;
                server.SetModEnabled(m, !m.Enabled); Note("Turned " + (m.Enabled ? "off " : "on ") + m.Title); LoadMods();
            });
            Click("DeleteModBtn", () =>
            {
                var m = El<DataGrid>("ModsGrid").SelectedItem as ModInfo;
                if (m == null) throw new UserError("Select a mod first.");
                server.RequireStopped("delete mods");
                if (!Ask("Move " + m.Title + " to the Recycle Bin?" + (m.Folder.StartsWith("0_TFP_") || m.Folder.StartsWith("TFP_") ? "\n\nThis one comes with the game, and other mods may need it. Updating with Steam brings it back." : ""))) return;
                server.DeleteMod(m, new System.Windows.Interop.WindowInteropHelper(Window).Handle); Note("Deleted mod " + m.Title); LoadMods();
            });
            ClickAsync("InstallModBtn", async () =>
            {
                server.RequireStopped("install mods");
                var d = new Microsoft.Win32.OpenFileDialog { Title = "Choose a mod", Filter = "Zip files|*.zip" };
                if (d.ShowDialog(Window) != true) return;
                await Busy("Installing mod", async () =>
                {
                    List<string> n = await Task.Run(() => server.InstallMod(d.FileName));
                    Note("Installed " + string.Join(", ", n));
                });
                LoadMods();
            });

            ClickAsync("BackupBtn", () => Backup(false));
            ClickAsync("RestoreBtn", RestoreClicked);
            Click("OpenBackupsBtn", () => { Directory.CreateDirectory(BackupRoot); Process.Start("explorer.exe", "\"" + BackupRoot + "\""); });
            Click("BackupDirBtn", () =>
            {
                using (var d = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = BackupRoot, Description = "Where to keep backups" })
                    if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK) { settings.Set("backupRoot", d.SelectedPath); LoadBackups(); }
            });
            Click("UpdateBtn", () =>
            {
                server.RequireStopped("update it");
                if (!Ask("Open Steam to update and check the server files? A copy of your settings is saved first.")) return;
                settings.Set("preUpdate", server.BackupConfigs(BackupRoot));
                Process.Start("steam://validate/294420"); Note("Started a Steam update"); LoadBackups();
            });
            Click("PutBackBtn", () =>
            {
                server.RequireStopped("change its settings");
                string d = settings.Get("preUpdate", "");
                if (!Directory.Exists(d)) throw new UserError("There is no saved copy from before an update.");
                if (!Ask("Put back your settings from before the last update? Wait until Steam has finished.")) return;
                server.BackupConfigs(BackupRoot);
                int n = server.RestoreConfigValues(d); Note("Put back " + n + " settings"); LoadConfig();
                Info(n == 0 ? "Your settings had not changed." : "Put back " + n + " settings.");
            });

            Click("SaveAutoBtn", SaveAutomation);
            El<TabControl>("Tabs").SelectionChanged += (s, e) =>
            {
                if (e.OriginalSource != El<TabControl>("Tabs")) return;
                try { TabOpened(); } catch (Exception ex) { ShowError(ex); }
            };
            Window.Closing += Closing;
            Window.Closed += (s, e) => { timer.Stop(); telnet.Dispose(); };

            if (server.Remote) SetBanner("You opened this over the network. You can read logs and change settings here. To start, stop, back up or manage mods and players, open it on the server PC from the server's own folder.");
            foreach (string b in new[] { "ToggleModBtn", "InstallModBtn", "DeleteModBtn", "BackupBtn", "RestoreBtn", "UpdateBtn", "PutBackBtn", "SaveAutoBtn", "AddAdminBtn", "RemoveAdminBtn" })
                El<Button>(b).IsEnabled = !server.Remote;
            map = new MapTab(Window, server, Cfg, () => log, () => players, Note, edits) { TestFile = mapFile };
            map.LiveToggled += () => { nextPlayers = nextClock = DateTime.MinValue; };
            SetUpWorlds();
            LoadConfig(); LoadMods(); LoadAutomation(); LoadBackups();
            SetUpWeb(dataDir);
            timer.Tick += async (s, e) => await Tick();
            Window.Loaded += async (s, e) => { await Tick(); timer.Start(); if (shots != null) await TakeShots(); };
        }

        string BackupRoot
        {
            get { return settings.Get("backupRoot", System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "7DTD Server Backups")); }
        }

        // ------------------------------------------------ the once-a-second check
        async Task Tick()
        {
            if (ticking) return;
            ticking = true;
            try
            {
                Snapshot s = await Task.Run(() => Look());
                last = s;
                running = s.Running; startedAt = s.Started; memory = s.Memory;
                if (s.NewLog) El<TextBox>("ConsoleBox").Clear();
                if (s.Text.Length > 0)
                    AppendConsole(string.Join("\n", s.Text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !Logs.IsNoise(l))) + "\n");
                if (!running && !server.Remote) { telnet.Close(); players = null; }
                await CheckTelnet();
                await PollPlayers();
                HandleExit();
                wasRunning = running;
                Show();
                TryWeb();
                await RunAutomation();
            }
            catch (Exception e) { El<TextBlock>("SubText").Text = e.Message; }
            finally { ticking = false; }
        }

        Snapshot Look()
        {
            var s = new Snapshot();
            using (Process p = server.FindProcess())
                if (p != null)
                {
                    s.Running = true;
                    try { s.Started = p.StartTime; s.Memory = p.WorkingSet64; } catch (Exception) { }
                }
            string path = Logs.Newest(server.Dir);
            // Just after Start the newest log is still the previous run's.
            if (expectedLog != null && s.Running && path != expectedLog) path = null;
            if (path != null)
            {
                if (path != log.Path) { log = new LogInfo { Path = path }; logPos = 0; s.NewLog = true; }
                s.Text = Logs.ReadFrom(path, ref logPos, 64 * 1024 * 1024);
                Logs.Scan(s.Text, log);
            }
            else if (s.Running && log.Path != null) { log = new LogInfo(); logPos = 0; s.NewLog = true; }
            s.Cfg = server.Config.Load().GroupBy(i => i.Name).ToDictionary(g => g.Key, g => g.First().Value);
            s.Epic = server.EpicOn();
            return s;
        }

        string Cfg(string k) { string v; return last.Cfg.TryGetValue(k, out v) ? v : ""; }
        bool Ready { get { return running && log.Ready; } }

        async Task CheckTelnet()
        {
            if (!Ready || telnet.Connected || server.Remote || DateTime.Now < nextTelnet) return;
            nextTelnet = DateTime.Now.AddSeconds(5);
            if (Cfg("TelnetEnabled") != "true") { telnetProblem = "Turn on TelnetEnabled in Settings and restart so this app can send commands."; return; }
            int port;
            int.TryParse(Cfg("TelnetPort"), out port);
            string pw = Cfg("TelnetPassword");
            try { await Task.Run(() => telnet.Connect(port, pw)); telnetProblem = null; nextPlayers = DateTime.MinValue; }
            catch (UserError e) { telnetProblem = e.Message; nextTelnet = DateTime.Now.AddSeconds(20); }
        }

        async Task PollPlayers()
        {
            if (!telnet.Connected || polling || DateTime.Now < nextPlayers) return;
            polling = true;
            bool webMapOpen = DateTime.Now < webMapUntil;
            nextPlayers = DateTime.Now.AddSeconds(OnMap && map.Live ? 1.5 : webMapOpen ? 4 : OnMap || DateTime.Now < webPanelUntil ? 10 : 30);
            try
            {
                List<string> o = await Task.Run(() => telnet.Query("lp", Player.ListEnd, 5000));
                if (o == null) return;
                players = Player.Parse(o);
                if (OnMap && map.WantsThings || webMapOpen)
                {
                    List<string> e = await Task.Run(() => telnet.Query("le", Player.ListEnd, 5000));
                    if (e != null) { webThings = Thing.Parse(e); if (OnMap && map.WantsThings) map.SetThings(webThings); }
                }
                if ((OnMap && map.Live || webMapOpen) && DateTime.Now >= nextClock)
                {
                    nextClock = DateTime.Now.AddSeconds(10);
                    List<string> t = await Task.Run(() => telnet.Query("gettime", new Regex("^Day \\d+,"), 3000));
                    if (t != null) { webClock = t.Last(); if (OnMap) map.SetClock(webClock); }
                }
                var g = El<DataGrid>("PlayersGrid");
                var sel = g.SelectedItem as Player;
                g.ItemsSource = players;
                if (sel != null) g.SelectedItem = players.FirstOrDefault(p => p.EntityId == sel.EntityId);
                if (OnMap) map.RefreshLive();
            }
            catch (UserError) { }
            finally { polling = false; }
        }

        void HandleExit()
        {
            if (!wasRunning || running || server.Remote) return;
            if (expectedStop) { Note("Server stopped"); return; }
            if (log.EpicFailure && !log.Ready) { Note("Server closed because Epic refused its sign-in"); return; }
            if (log.CleanExit) { Note("Server shut down"); return; }
            Note("Server crashed" + (log.LastError == null ? "" : ": " + log.LastError));
            crashes.Add(DateTime.Now);
            crashes.RemoveAll(t => t < DateTime.Now.AddMinutes(-30));
            if (!settings.GetBool("autoRestart") || busy) return;
            if (crashes.Count > 3) { Note("Not restarting: too many crashes in 30 minutes"); return; }
            try { StartNow(); Note("Restarted after the crash"); } catch (Exception e) { Note("Could not restart: " + e.Message); }
        }

        // ------------------------------------------------ drawing the state
        void Show()
        {
            string state; Color c;
            if (busy) { state = busyText; c = Color.FromRgb(0xC9, 0x8A, 0x12); }
            else if (server.Remote)
            {
                bool up = log.Ready && !log.CleanExit;
                state = up ? "Running, according to its log" : log.CleanExit ? "Stopped, according to its log" : "No sign that it finished starting";
                c = up ? Color.FromRgb(0x2F, 0x85, 0x4A) : Color.FromRgb(0x8A, 0x8D, 0x88);
            }
            else if (Ready) { state = "Running"; c = Color.FromRgb(0x2F, 0x85, 0x4A); }
            else if (running) { state = "Starting"; c = Color.FromRgb(0xC9, 0x8A, 0x12); }
            else { state = "Stopped"; c = Color.FromRgb(0x8A, 0x8D, 0x88); }
            El<TextBlock>("StateText").Text = state;
            El<Ellipse>("Dot").Fill = new SolidColorBrush(c);
            string max = Cfg("ServerMaxPlayerCount");
            El<TextBlock>("SubText").Text = Cfg("ServerName") + (players != null ? "  |  " + players.Count + " of " + max + " players" : "");

            bool local = !server.Remote;
            El<Button>("StartBtn").IsEnabled = local && !busy && !running;
            El<Button>("StopBtn").IsEnabled = local && !busy && running;
            El<Button>("RestartBtn").IsEnabled = local && !busy && running;
            foreach (string b in new[] { "SayBtn", "SaveWorldBtn", "DayBtn", "NightBtn", "AirdropBtn", "SendBtn", "KickBtn", "BanBtn", "AdminBtn", "UnbanBtn", "RefreshPlayersBtn" })
                El<Button>(b).IsEnabled = telnet.Connected;
            foreach (string b in new[] { "BackupBtn", "RestoreBtn", "InstallModBtn", "ToggleModBtn", "DeleteModBtn", "UpdateBtn", "PutBackBtn", "EpicBtn" })
                El<Button>(b).IsEnabled = !busy && (local || b == "EpicBtn");

            El<TextBlock>("PlayersTitle").Text = players == null ? "Players online" : "Players online: " + players.Count;
            El<Button>("EpicBtn").Content = last.Epic ? "Run without Epic" : "Turn Epic and anti-cheat back on";
            El<TextBlock>("EpicText").Text = last.Epic
                ? "Epic sign-in is on. If Epic refuses the server and it closes at startup, you can run without it."
                : "The server is running without Epic. Only Steam players can join, and Easy Anti-Cheat is off.";

            ShowFacts(max);
            ShowIssues();
        }

        string factsShown, issuesShown;
        void ShowFacts(string max)
        {
            var f = new List<string[]>();
            f.Add(new[] { "Players", players == null ? "Not known" : players.Count + " of " + max });
            f.Add(new[] { "Up for", Ready || running ? (startedAt.HasValue ? Span(DateTime.Now - startedAt.Value) : "Not known") : server.Remote ? "Not known over the network" : "Not running" });
            f.Add(new[] { "Memory used", running && memory > 0 ? (memory / 1073741824.0).ToString("0.0") + " GB" : server.Remote ? "Not known over the network" : "None" });
            f.Add(new[] { "Server speed", running && log.Fps != null ? log.Fps + " FPS" : "Not known" });
            f.Add(new[] { "World", Cfg("GameWorld") + ", saved as " + Cfg("GameName") });
            f.Add(new[] { "Port", Cfg("ServerPort") });
            f.Add(new[] { "Game version", log.Version ?? "Not known" });
            facts = f;
            string key = string.Join("|", f.Select(x => x[1]));
            if (key == factsShown) return;
            factsShown = key;
            var g = El<Grid>("Facts");
            g.Children.Clear(); g.RowDefinitions.Clear();
            for (int i = 0; i < f.Count; i++)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int j = 0; j < 2; j++)
                {
                    var t = new TextBlock { Text = f[i][j], Margin = new Thickness(0, 6, 0, 6), TextWrapping = TextWrapping.Wrap };
                    if (j == 0) t.Foreground = (Brush)Window.FindResource("Muted");
                    Grid.SetRow(t, i); Grid.SetColumn(t, j);
                    g.Children.Add(t);
                }
            }
        }

        void ShowIssues()
        {
            var l = new List<string>();
            if (Cfg("ServerPassword") == "" && Cfg("ServerVisibility") == "2")
                l.Add("Anyone can join: the server is public and has no password." + (Cfg("EACEnabled") == "false" ? " Anti-cheat is also off." : "") + " Set ServerPassword in Settings.");
            if (!running && log.EpicFailure && !log.Ready)
                l.Add("The last start failed because Epic refused the server's sign-in. " + (last.Epic ? "Try again later, or run without Epic below." : "Epic is off now, so start it again."));
            else if (!running && !server.Remote && log.Path != null && !log.CleanExit && !expectedStop)
                l.Add("The server's last run ended without shutting down properly." + (log.LastError == null ? "" : " Last error: " + log.LastError));
            if (restartNeeded && running) l.Add("Restart the server to use your new settings.");
            if (Ready && telnetProblem != null && !telnet.Connected) l.Add(telnetProblem);
            issues = l;
            string key = string.Join("|", l);
            if (key == issuesShown) return;
            issuesShown = key;
            var p = El<StackPanel>("Issues");
            p.Children.Clear();
            foreach (string s in l)
                p.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xFB, 0xF0, 0xD3)), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE3, 0xCC, 0x8B)),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(0, 0, 0, 10),
                    Child = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap }
                });
        }

        static string Span(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "Less than a minute";
            return (t.Days > 0 ? t.Days + " d " : "") + (t.TotalHours >= 1 ? t.Hours + " h " : "") + t.Minutes + " min";
        }

        // ------------------------------------------------ start and stop
        async Task StartClicked()
        {
            if (Cfg("ServerPassword") == "" && Cfg("ServerVisibility") == "2"
                && !Ask("The server is public and has no password, so anyone can join." + (Cfg("EACEnabled") == "false" ? " Anti-cheat is off too." : "") + "\n\nStart it anyway?")) return;
            StartNow();
            Note("Started the server");
            await Tick();
        }
        void StartNow()
        {
            expectedLog = server.Start();
            expectedStop = false; restartNeeded = false; telnetProblem = null; nextTelnet = DateTime.MinValue;
        }

        async Task<bool> Stop(bool interactive, bool force = false)
        {
            bool stopped = false;
            await Busy("Stopping", async () =>
            {
                if (telnet.Connected)
                {
                    telnet.Send("saveworld");
                    await Task.Delay(3000);
                    expectedStop = true;
                    telnet.Send("shutdown");
                    stopped = await WaitForExit(90);
                }
                if (!stopped && !interactive && !force) Note(telnet.Connected ? "The server has not closed after 90 seconds" : "The server is not accepting commands, so it could not be asked to close");
                if (!stopped && (force || interactive && Ask((telnet.Connected ? "The server has not closed after 90 seconds." : "The server is not accepting commands, so it cannot be asked to save and close.")
                    + "\n\nForce it to close? Anything not saved yet will be lost.")))
                {
                    expectedStop = true;
                    using (Process p = server.FindProcess()) if (p != null) p.Kill();
                    stopped = await WaitForExit(15);
                }
                if (!stopped) expectedStop = false;
            });
            return stopped;
        }
        async Task<bool> WaitForExit(int seconds)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                using (Process p = server.FindProcess()) if (p == null) return true;
                await Task.Delay(500);
            }
            return false;
        }
        async Task Restart(bool interactive)
        {
            if (!await Stop(interactive)) { Note("Restart cancelled: the server is still running"); return; }
            StartNow();
            Note("Restarted the server");
        }

        async Task Busy(string text, Func<Task> work)
        {
            if (busy) throw new UserError("Wait for this to finish first: " + busyText + ".");
            busy = true; busyText = text; Show();
            try { await work(); }
            finally { busy = false; Show(); }
        }

        void ToggleEpic()
        {
            bool on = !last.Epic;
            if (!Ask(on
                ? "Turn Epic sign-in and Easy Anti-Cheat back on? If Epic is still refusing servers, this one will close at startup."
                : "Run without Epic?\n\nThis turns off Easy Anti-Cheat, so cheaters are not blocked and could pose as other players. Only Steam players can join. Set a password if the server is public.")) return;
            server.SetEpic(on, BackupRoot);
            restartNeeded = running;
            Note(on ? "Turned Epic and anti-cheat on" : "Turned Epic and anti-cheat off");
            LoadConfig();
        }

        // ------------------------------------------------ console
        void AppendConsole(string t)
        {
            if (t.Trim().Length == 0) return;
            KeepLines(t);
            var b = El<TextBox>("ConsoleBox");
            bool atEnd = b.VerticalOffset >= b.ExtentHeight - b.ViewportHeight - 30;
            if (b.Text.Length + t.Length > 400000)
            {
                string all = b.Text + t;
                all = all.Substring(all.Length - 250000);
                b.Text = all.Substring(all.IndexOf('\n') + 1);
            }
            else b.AppendText(t);
            if (atEnd) b.ScrollToEnd();
        }
        void SendCommand()
        {
            var b = El<TextBox>("CommandBox");
            string c = b.Text.Trim();
            if (c == "") return;
            if (Regex.IsMatch(c, "^(shutdown|sd)\\b", RegexOptions.IgnoreCase) && !Ask("Shut the server down?")) return;
            RunCommand(c);
            El<TextBox>("ConsoleBox").ScrollToEnd();
            history.Add(c); historyAt = history.Count; b.Clear();
        }
        void RunCommand(string c)
        {
            telnet.Send(c);
            if (Regex.IsMatch(c, "^(shutdown|sd)\\b", RegexOptions.IgnoreCase)) expectedStop = true;
            AppendConsole("> " + Regex.Replace(c, "\\s+", " ") + "\n");
        }
        void CommandKey(object s, KeyEventArgs e)
        {
            var b = El<TextBox>("CommandBox");
            if (e.Key == Key.Enter) { try { SendCommand(); } catch (Exception ex) { ShowError(ex); } e.Handled = true; }
            else if ((e.Key == Key.Up || e.Key == Key.Down) && history.Count > 0)
            {
                historyAt = Math.Max(0, Math.Min(history.Count, historyAt + (e.Key == Key.Up ? -1 : 1)));
                b.Text = historyAt < history.Count ? history[historyAt] : "";
                b.CaretIndex = b.Text.Length; e.Handled = true;
            }
        }

        // ------------------------------------------------ players
        Player Picked()
        {
            var p = El<DataGrid>("PlayersGrid").SelectedItem as Player;
            if (p == null) throw new UserError("Select a player first.");
            return p;
        }
        void KickPlayer(Player p, string reason) { telnet.Send("kick " + p.EntityId + " \"" + Clean(reason) + "\""); After(null); }
        void BanPlayer(Player p, int days) { telnet.Send("ban add " + p.EntityId + " " + days + " days"); After(null); }
        async void After(string note)
        {
            if (note != null) Note(note);
            await Task.Delay(1500);
            nextPlayers = DateTime.MinValue;
            try { LoadAccess(); } catch (Exception) { }
        }
        // ------------------------------------------------ settings
        class Row { public ConfigItem Item; public Func<string> Get; public FrameworkElement View; public string Group; }
        readonly List<Row> rows = new List<Row>();
        readonly Dictionary<string, TextBlock> groupHeads = new Dictionary<string, TextBlock>();

        static readonly string[][] Groups = {
            new[] { "Server", "^(ServerName|ServerDescription|ServerWebsiteURL|ServerPassword|ServerLogin|Region|Language|ServerVisibility|ServerMaxPlayer|ServerReserved|ServerAdminSlots|AdminFile)" },
            new[] { "World", "^(Game|World|Build|Sandbox|PlayerSafe|Bedroll|AllowSpawn|Camera|MaxChunkAge|SaveData|PersistentPlayer|MaxUncovered)" },
            new[] { "Players and land claims", "^(PartyShared|PlayerKilling|LandClaim)" },
            new[] { "Zombies, animals and performance", "^(MaxSpawned|MaxQueued|ServerMaxAllowed|ServerMaxWorld|DynamicMesh)" },
            new[] { "Network, remote control and security", "." } };

        static readonly Dictionary<string, string[]> Choices = new Dictionary<string, string[]> {
            { "Region", "NorthAmericaEast,NorthAmericaWest,CentralAmerica,SouthAmerica,Europe,Russia,Asia,MiddleEast,Africa,Oceania".Split(',') },
            { "ServerVisibility", new[] { "2=Public", "1=Friends only", "0=Not listed" } },
            { "PlayerKillingMode", new[] { "0=No killing", "1=Kill allies only", "2=Kill strangers only", "3=Kill everyone" } },
            { "LandClaimDecayMode", new[] { "0=Slow", "1=Fast", "2=None" } },
            { "HideCommandExecutionLog", new[] { "0=Show everything", "1=Hide from Telnet", "2=Also hide from players", "3=Hide everything" } },
            { "AllowSpawnNearFriend", new[] { "0=Never", "1=Always", "2=Only in the forest" } },
            { "CameraRestrictionMode", new[] { "0=Players choose", "1=First person only", "2=Third person only" } } };

        void LoadConfig()
        {
            var panel = El<StackPanel>("CfgPanel");
            panel.Children.Clear(); rows.Clear(); groupHeads.Clear();
            var items = server.Config.Load();
            foreach (string[] g in Groups)
            {
                var head = new TextBlock { Text = g[0], Style = (Style)Window.FindResource("H2") };
                panel.Children.Add(head); groupHeads[g[0]] = head;
                foreach (ConfigItem i in items.Where(x => Groups.First(y => Regex.IsMatch(x.Name, y[1])) == g))
                {
                    Row r = MakeRow(i); r.Group = g[0];
                    rows.Add(r); panel.Children.Add(r.View);
                }
            }
            FilterConfig(); ShowCfgStatus();
        }

        static string Label(string name) { return Regex.Replace(name, "(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " "); }
        Row MakeRow(ConfigItem i)
        {
            var r = new Row { Item = i };
            var g = new Grid { Margin = new Thickness(0, 7, 0, 7) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var name = new TextBlock { Text = Label(i.Name), ToolTip = i.Name, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 12, 0) };
            FrameworkElement ed;
            string[] ch;
            if (i.Value == "true" || i.Value == "false")
            {
                var c = new CheckBox { IsChecked = i.Value == "true", Content = "On", Margin = new Thickness(0, 6, 0, 0) };
                c.Click += (s, e) => ShowCfgStatus();
                r.Get = () => c.IsChecked == true ? "true" : "false"; ed = c;
            }
            else if (Choices.TryGetValue(i.Name, out ch) && ch.Any(x => x.Split('=')[0] == i.Value))
            {
                var c = new ComboBox();
                foreach (string x in ch) c.Items.Add(new ComboBoxItem { Tag = x.Split('=')[0], Content = x.Split('=').Last() });
                c.SelectedIndex = Array.FindIndex(ch, x => x.Split('=')[0] == i.Value);
                c.SelectionChanged += (s, e) => ShowCfgStatus();
                // Scrolling the page must not change a value.
                c.PreviewMouseWheel += (s, e) =>
                {
                    if (c.IsDropDownOpen) return;
                    e.Handled = true;
                    ((UIElement)c.Parent).RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent });
                };
                r.Get = () => (string)((ComboBoxItem)c.SelectedItem).Tag; ed = c;
            }
            else
            {
                var t = new TextBox { Text = i.Value };
                t.TextChanged += (s, e) => ShowCfgStatus();
                r.Get = () => t.Text; ed = t;
            }
            ed.VerticalAlignment = VerticalAlignment.Top;
            System.Windows.Automation.AutomationProperties.SetName(ed, i.Name);
            var note = new TextBlock { Text = i.Description, Style = (Style)Window.FindResource("Note"), Margin = new Thickness(16, 5, 0, 0) };
            Grid.SetColumn(ed, 1); Grid.SetColumn(note, 2);
            g.Children.Add(name); g.Children.Add(ed); g.Children.Add(note);
            r.View = g;
            return r;
        }

        void FilterConfig()
        {
            string q = El<TextBox>("CfgSearch").Text.Trim().Replace(" ", "");
            foreach (Row r in rows)
                r.View.Visibility = q == "" || (r.Item.Name + r.Item.Description.Replace(" ", "")).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var h in groupHeads)
                h.Value.Visibility = rows.Any(r => r.Group == h.Key && r.View.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        }
        List<Row> Changed() { return rows.Where(r => r.Get() != r.Item.Value).ToList(); }
        void ShowCfgStatus()
        {
            int n = Changed().Count;
            El<TextBlock>("CfgStatus").Text = n == 0 ? "Changes take effect the next time the server starts." : n + (n == 1 ? " unsaved change" : " unsaved changes");
            El<Button>("SaveCfgBtn").IsEnabled = n > 0;
            El<Button>("ReloadCfgBtn").IsEnabled = n > 0;
        }
        void SaveConfig()
        {
            var ch = Changed();
            var bad = ch.Select(r => ServerConfig.Validate(r.Item.Name, r.Item.Value, r.Get())).Where(x => x != null).ToList();
            if (bad.Count > 0) throw new UserError(string.Join("\n", bad));
            if (ch.Any(r => r.Item.Name == "EACEnabled" && r.Get() == "false") && !Ask("Turn off Easy Anti-Cheat? Cheaters will not be blocked from joining.")) return;
            if (ch.Any(r => r.Item.Name == "TelnetPassword" && r.Get() != "") && !Ask("With a Telnet password set, the server accepts remote commands from other PCs over an unencrypted connection. This app does not need one.\n\nSet it anyway?")) return;
            ApplyConfig(ch.ToDictionary(r => r.Item.Name, r => r.Get()), "Changed settings: ");
            LoadConfig();
            El<TextBlock>("CfgStatus").Text = running ? "Saved. Restart the server to use the new settings." : "Saved.";
        }

        void ApplyConfig(Dictionary<string, string> ch, string note)
        {
            server.BackupConfigs(BackupRoot);
            server.Config.Save(ch);
            if (running) restartNeeded = true;
            Note(note + string.Join(", ", ch.Keys));
        }

        // ------------------------------------------------ mods, backups, automation
        void LoadMods() { El<DataGrid>("ModsGrid").ItemsSource = server.Mods(); }

        void LoadBackups()
        {
            El<DataGrid>("BackupsGrid").ItemsSource = Backups.List(BackupRoot);
            El<TextBlock>("BackupNote").Text = "Each backup holds all saved games, generated worlds and server settings. Kept in " + BackupRoot;
        }

        async Task Backup(bool auto)
        {
            await Busy("Backing up", async () =>
            {
                if (telnet.Connected) { telnet.Send("saveworld"); await Task.Delay(5000); }
                string root = BackupRoot; string data = server.UserDataDir(log);
                int keep = settings.GetInt("backupKeep", 10);
                string f = await Task.Run(() => { string r = Backups.Create(server, data, root, auto); if (auto) Backups.Prune(root, keep); return r; });
                Note("Backed up to " + System.IO.Path.GetFileName(f));
            });
            LoadBackups();
        }

        async Task RestoreClicked()
        {
            var b = El<DataGrid>("BackupsGrid").SelectedItem as BackupFile;
            if (b == null) throw new UserError("Select a backup first.");
            server.RequireStopped("restore a backup");
            if (!Ask("Go back to the saved games from " + b.When.ToString("yyyy-MM-dd HH:mm") + "?\n\nThis replaces every saved game in the server's data folder. Your current ones are kept in a renamed folder. Server settings are not changed.")) return;
            List<string> old = null;
            await Busy("Restoring", async () => { string data = server.UserDataDir(log); old = await Task.Run(() => Backups.Restore(server, data, b.Path)); });
            Note("Restored " + b.Name);
            Info("Restored." + (old.Count == 0 ? "" : "\n\nYour previous data is in:\n" + string.Join("\n", old)));
        }

        void LoadAutomation()
        {
            El<CheckBox>("AutoRestartChk").IsChecked = settings.GetBool("autoRestart");
            El<CheckBox>("DailyChk").IsChecked = settings.GetBool("daily");
            El<CheckBox>("AutoBackupChk").IsChecked = settings.GetBool("autoBackup");
            El<TextBox>("DailyTime").Text = settings.Get("dailyTime", "04:00");
            El<TextBox>("BackupHours").Text = settings.Get("backupHours", "6");
            El<TextBox>("BackupKeep").Text = settings.Get("backupKeep", "10");
        }
        void SaveAutomation()
        {
            DateTime t; int h, k;
            string time = El<TextBox>("DailyTime").Text.Trim();
            if (!DateTime.TryParseExact(time, new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) throw new UserError("Enter the restart time like 04:00.");
            if (!int.TryParse(El<TextBox>("BackupHours").Text, out h) || h < 1) throw new UserError("Backup hours must be a whole number, 1 or more.");
            if (!int.TryParse(El<TextBox>("BackupKeep").Text, out k) || k < 1) throw new UserError("Keep at least 1 backup.");
            settings.Set("autoRestart", El<CheckBox>("AutoRestartChk").IsChecked == true ? "true" : "false");
            settings.Set("daily", El<CheckBox>("DailyChk").IsChecked == true ? "true" : "false");
            settings.Set("autoBackup", El<CheckBox>("AutoBackupChk").IsChecked == true ? "true" : "false");
            settings.Set("dailyTime", t.ToString("HH:mm", CultureInfo.InvariantCulture));
            settings.Set("backupHours", h.ToString()); settings.Set("backupKeep", k.ToString());
            El<TextBlock>("AutoStatus").Text = "Saved.";
        }

        DateTime nextBackupTry;
        async Task RunAutomation()
        {
            if (server.Remote || busy || !Ready || !telnet.Connected) return;
            try
            {
                if (settings.GetBool("daily"))
                {
                    DateTime now = DateTime.Now;
                    DateTime at = now.Date + DateTime.ParseExact(settings.Get("dailyTime", "04:00"), "HH:mm", CultureInfo.InvariantCulture).TimeOfDay;
                    if (at < now.AddMinutes(-1)) at = at.AddDays(1);
                    string key = at.ToString("s");
                    double left = (at - now).TotalMinutes;
                    if (left <= 0 && restartedOn != key) { restartedOn = key; await Restart(false); return; }
                    if (left > 0 && left <= 1 && warned1 != key) { warned1 = warned5 = key; telnet.Send("say \"Server restarts in 1 minute\""); }
                    else if (left > 1 && left <= 5 && warned5 != key) { warned5 = key; telnet.Send("say \"Server restarts in 5 minutes\""); }
                }
                if (settings.GetBool("autoBackup") && DateTime.Now >= nextBackupTry)
                {
                    BackupFile newest = Backups.List(BackupRoot).FirstOrDefault(b => b.Kind == "Automatic");
                    nextBackupTry = DateTime.Now.AddMinutes(1);
                    if (newest == null || DateTime.Now - newest.When >= TimeSpan.FromHours(settings.GetInt("backupHours", 6)))
                    {
                        nextBackupTry = DateTime.Now.AddMinutes(15);
                        await Backup(true);
                    }
                }
            }
            catch (Exception e) { Note("Automation problem: " + e.Message); }
        }

        string OpenTab { get { return (string)((TabItem)El<TabControl>("Tabs").SelectedItem).Header; } }
        bool OnMap { get { return OpenTab == "Map" && Window.WindowState != WindowState.Minimized; } }
        async void ShowWorlds() { try { await LoadWorlds(); } catch (Exception e) { ShowError(e); } }
        async void ShowMap() { try { await map.Opened(); } catch (Exception e) { ShowError(e); } }

        void TabOpened()
        {
            switch (OpenTab)
            {
                case "Console": Window.Dispatcher.BeginInvoke(new Action(() => El<TextBox>("ConsoleBox").ScrollToEnd()), DispatcherPriority.Background); break;
                case "Players": LoadAccess(); nextPlayers = DateTime.MinValue; break;
                case "Admins": LoadAccess(); break;
                case "Map": nextPlayers = DateTime.MinValue; ShowMap(); break;
                case "Worlds": ShowWorlds(); break;
                case "Settings": if (Changed().Count == 0) LoadConfig(); break;
                case "Mods": LoadMods(); break;
                case "Backups": LoadBackups(); break;
                case "Web": webShown = null; ShowWeb(); break;
            }
        }

        void Closing(object s, System.ComponentModel.CancelEventArgs e)
        {
            if (shots != null) return;
            if (busy) { Info("Wait for this to finish first: " + busyText + "."); e.Cancel = true; return; }
            if (making != null && !Ask("A world is still being made. Close anyway and lose it?")) { e.Cancel = true; return; }
            if (map.Saving && !Ask("A map image is still being saved. Close anyway and lose it?")) { e.Cancel = true; return; }
            if (Changed().Count > 0 && !Ask("Close without saving your changed settings?")) { e.Cancel = true; return; }
            bool auto = running && (settings.GetBool("autoRestart") || settings.GetBool("daily") || settings.GetBool("autoBackup"));
            if ((auto || web.On) && !Ask("Close the app? " + (running ? "The server keeps running, but " : "") + (auto && web.On ? "automatic restarts, backups and the web panel stop." : auto ? "automatic restarts and backups stop." : "the web panel stops."))) e.Cancel = true;
        }

        // ------------------------------------------------ small helpers
        void Note(string t)
        {
            activity.Insert(0, DateTime.Now.ToString("HH:mm") + "  " + t);
            if (activity.Count > 12) activity.RemoveAt(12);
            El<TextBlock>("ActivityText").Text = string.Join("\n", activity);
        }
        static string Clean(string s) { return Regex.Replace(s, "[\"\\r\\n]", " ").Trim(); }
        void SetBanner(string t) { El<TextBlock>("BannerText").Text = t; El<Border>("Banner").Visibility = Visibility.Visible; }
        bool Ask(string q) { return MessageBox.Show(Window, q, Window.Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK; }
        void Info(string t) { MessageBox.Show(Window, t, Window.Title, MessageBoxButton.OK, MessageBoxImage.Information); }
        void ShowError(Exception e) { MessageBox.Show(Window, e.Message, Window.Title, MessageBoxButton.OK, MessageBoxImage.Warning); }

        string Prompt(string title, string label, string def)
        {
            var box = new TextBox { Text = def, Padding = new Thickness(6, 5, 6, 5), Margin = new Thickness(0, 6, 0, 14) };
            var ok = new Button { Content = "OK", IsDefault = true, Width = 90, Padding = new Thickness(0, 6, 0, 6), Margin = new Thickness(0, 0, 8, 0) };
            var no = new Button { Content = "Cancel", IsCancel = true, Width = 90, Padding = new Thickness(0, 6, 0, 6) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok); buttons.Children.Add(no);
            var p = new StackPanel { Margin = new Thickness(18) };
            p.Children.Add(new TextBlock { Text = label }); p.Children.Add(box); p.Children.Add(buttons);
            var w = new Window { Title = title, Content = p, Owner = Window, Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = Window.FontFamily, FontSize = 14 };
            ok.Click += (s, e) => w.DialogResult = true;
            w.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            return w.ShowDialog() == true ? box.Text : null;
        }

        // Saves a picture of every tab, for checking the layout.
        async Task TakeShots()
        {
            Directory.CreateDirectory(shots);
            await Task.Delay(4000);
            var tabs = El<TabControl>("Tabs");
            for (int i = 0; i < tabs.Items.Count; i++)
            {
                tabs.SelectedIndex = i;
                await Task.Delay(1500);
                for (int t = 0; OpenTab == "Map" && !map.Drawn && t < 60; t++) await Task.Delay(500);
                if (OpenTab == "Map" && telnet.Connected) { map.StartLive(); await Task.Delay(9000); }
                await Task.Delay(300);
                var root = (FrameworkElement)Window.Content;
                var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                var bg = new DrawingVisual();
                using (DrawingContext dc = bg.RenderOpen()) dc.DrawRectangle(Window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                bmp.Render(bg); bmp.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(System.IO.Path.Combine(shots, i + "_" + ((TabItem)tabs.Items[i]).Header + ".png"))) enc.Save(fs);
            }
            Window.Close();
        }
    }
}
