using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SevenDaysManager
{
    // The zoomable map itself.
    public class MapView : FrameworkElement
    {
        public WorldMap Map;
        public BitmapSource Ground;
        public MapOptions Options = new MapOptions();
        public LiveData Live;
        public double Scale = 0.1;         // pixels per block
        public double U, V;                // map position at the top-left corner
        public event Action<Point> Hover;
        public event Action Moved, Dragged, Cancelled;
        public event Action<Point> Clicked, Menu;
        Point? drag, pressed;
        bool fitted = true;

        public MapView()
        {
            ClipToBounds = true; Focusable = true;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
            SizeChanged += (s, e) => { if (fitted) Fit(); };
        }
        double FitScale { get { return Map == null || ActualWidth < 1 ? 0.1 : Math.Min(ActualWidth, ActualHeight) / Map.Size; } }

        public void Fit()
        {
            if (Map == null || ActualWidth < 1) return;
            Scale = FitScale; fitted = true;
            U = (Map.Size - ActualWidth / Scale) / 2; V = (Map.Size - ActualHeight / Scale) / 2;
            Changed();
        }
        void Changed() { InvalidateVisual(); if (Moved != null) Moved(); }

        public void Zoom(double by, Point at)
        {
            if (Map == null) return;
            double s = Math.Max(FitScale, Math.Min(8, Scale * by));
            if (s <= FitScale * 1.0001) { Fit(); return; }
            U += at.X / Scale - at.X / s; V += at.Y / Scale - at.Y / s;
            Scale = s; fitted = false;
            Keep();
        }
        // Stops the map being dragged out of sight.
        void Keep()
        {
            double w = ActualWidth / Scale, h = ActualHeight / Scale, n = Map.Size;
            U = w >= n ? (n - w) / 2 : Math.Max(0, Math.Min(n - w, U));
            V = h >= n ? (n - h) / 2 : Math.Max(0, Math.Min(n - h, V));
            Changed();
        }
        public void Pan(double dx, double dy) { if (Map == null) return; U -= dx / Scale; V -= dy / Scale; Keep(); }

        public void Center(Point p)
        {
            if (Map == null || ActualWidth < 1) return;
            if (fitted) { Scale = Math.Max(FitScale, 1.2); fitted = false; }
            U = p.X - ActualWidth / Scale / 2; V = p.Y - ActualHeight / Scale / 2;
            Keep();
        }

        // The part of the world on screen, in map coordinates.
        public Rect Visible()
        {
            var r = new Rect(U, V, Math.Max(1, ActualWidth / Scale), Math.Max(1, ActualHeight / Scale));
            r.Intersect(new Rect(0, 0, Map.Size, Map.Size));
            return r;
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x24, 0x2A)), null, new Rect(0, 0, ActualWidth, ActualHeight));
            if (Map == null || Ground == null) return;
            dc.DrawImage(Ground, new Rect(-U * Scale, -V * Scale, Map.Size * Scale, Map.Size * Scale));
            Map.DrawOverlay(dc, ActualWidth, ActualHeight, U, V, Scale, 12 * Options.TextScale, Options, Live);
        }
        protected override void OnMouseWheel(MouseWheelEventArgs e) { Zoom(e.Delta > 0 ? 1.25 : 0.8, e.GetPosition(this)); e.Handled = true; }
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { Focus(); drag = pressed = e.GetPosition(this); CaptureMouse(); }
        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            bool click = pressed.HasValue;
            drag = pressed = null; ReleaseMouseCapture();
            if (click && Map != null && Clicked != null) Clicked(Under(e.GetPosition(this)));
        }
        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            if (Map != null && Menu != null) Menu(Under(e.GetPosition(this)));
            e.Handled = true;
        }
        Point Under(Point p) { return new Point(U + p.X / Scale, V + p.Y / Scale); }
        protected override void OnLostMouseCapture(MouseEventArgs e) { drag = pressed = null; }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Map == null) return;
            Point p = e.GetPosition(this);
            // A hand is never perfectly still, so a few pixels still count as a click.
            if (pressed.HasValue && (p - pressed.Value).Length > 4) pressed = null;
            if (drag.HasValue && !pressed.HasValue) { Vector d = p - drag.Value; drag = p; Pan(d.X, d.Y); if (Dragged != null) Dragged(); }
            if (Hover != null) Hover(new Point(U + p.X / Scale, V + p.Y / Scale));
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            var mid = new Point(ActualWidth / 2, ActualHeight / 2);
            if (e.Key == Key.Left) Pan(60, 0);
            else if (e.Key == Key.Right) Pan(-60, 0);
            else if (e.Key == Key.Up) Pan(0, 60);
            else if (e.Key == Key.Down) Pan(0, -60);
            else if (e.Key == Key.Escape && Cancelled != null) Cancelled();
            else if (e.Key == Key.Enter && Map != null && Clicked != null) Clicked(Under(mid));
            else if (e.Key == Key.Add || e.Key == Key.OemPlus) Zoom(1.25, mid);
            else if (e.Key == Key.Subtract || e.Key == Key.OemMinus) Zoom(0.8, mid);
            else return;
            e.Handled = true;
        }
    }

    // Everything on the Map tab.
    public partial class MapTab
    {
        readonly Window window;
        readonly GameServer server;
        readonly Func<string, string> cfg;
        readonly Func<LogInfo> log;
        readonly Func<List<Player>> online;
        readonly Action<string> note;
        readonly MapView view = new MapView();
        string baseKey, worldKey;
        bool loading, filling;
        CancellationTokenSource saving;
        public bool Saving { get { return saving != null; } }
        public string Want;       // folder of a world to show when the tab opens
        public string TestFile;   // lets the tests skip the save dialog
        readonly Dictionary<string, List<Point>> trails = new Dictionary<string, List<Point>>();
        List<Thing> things = new List<Thing>();
        string follow;            // ID of the player to keep in view

        public bool Live { get { return !server.Remote && On("MapLive"); } }
        public bool WantsThings { get { return Live && (On("MapZombies") || On("MapAnimals") || On("MapVehicles") || On("MapDrops")); } }
        public void SetThings(List<Thing> t) { things = t; }
        public void SetClock(string t) { El<TextBlock>("MapClock").Text = Live ? t : ""; }
        public Exception LoadError;
        public bool Drawn { get { return view.Ground != null && !drawing || El<TextBlock>("MapStatus").Text != "" && !loading; } }

        T El<T>(string n) where T : class { return (T)window.FindName(n); }
        bool On(string n) { return El<CheckBox>(n).IsChecked == true; }

        public MapTab(Window window, GameServer server, Func<string, string> cfg, Func<LogInfo> log, Func<List<Player>> online, Action<string> note, MapEditStore edits)
        {
            this.edits = edits;
            this.window = window; this.server = server; this.cfg = cfg; this.log = log; this.online = online; this.note = note;
            System.Windows.Automation.AutomationProperties.SetName(view, "Map");
            El<Border>("MapHost").Child = view;
            foreach (string n in new[] { "MapShade", "MapWater", "MapRoads", "MapBuildings", "MapTraders", "MapGrid", "MapPlayers", "MapOffline", "MapClaims", "MapTrails", "MapZombies", "MapAnimals", "MapVehicles", "MapDrops" })
                El<CheckBox>(n).Click += async (s, e) => await Redraw();
            foreach (string n in new[] { "MapStyleBox", "MapLabels", "MapText" })
                El<ComboBox>(n).SelectionChanged += async (s, e) => await Redraw();
            El<ComboBox>("MapWorld").SelectionChanged += async (s, e) => { if (!filling) await LoadWorld(); };
            El<Button>("MapIn").Click += (s, e) => view.Zoom(1.5, new Point(view.ActualWidth / 2, view.ActualHeight / 2));
            El<Button>("MapOut").Click += (s, e) => view.Zoom(1 / 1.5, new Point(view.ActualWidth / 2, view.ActualHeight / 2));
            El<Button>("MapFit").Click += (s, e) => view.Fit();
            El<Button>("MapSave").Click += async (s, e) => await Save();
            El<ComboBox>("MapSize").SelectionChanged += (s, e) => ShowSize();
            El<ComboBox>("MapArea").SelectionChanged += (s, e) => ShowSize();
            El<CheckBox>("MapLive").Click += (s, e) => LiveChanged();
            El<ComboBox>("MapFollow").SelectionChanged += (s, e) =>
            {
                if (filling) return;
                var i = El<ComboBox>("MapFollow").SelectedItem as ComboBoxItem;
                follow = i == null ? null : (string)i.Tag;
                RefreshLive();
            };
            view.Dragged += () => { if (follow != null) El<ComboBox>("MapFollow").SelectedIndex = 0; };
            LiveChanged();
            SetUpEditing();
            view.Moved += ShowSize;
            view.Hover += p =>
            {
                if (p.X < 0 || p.Y < 0 || p.X >= view.Map.Size || p.Y >= view.Map.Size) return;
                if (onPick != null) return; // the line says what to click
                MapMarker mark = MarkerAt(p);
                Poi at = mark == null ? PlaceAt(p) : null;
                string extra = mark != null ? mark.Note : at != null ? at.Note : "";
                El<TextBlock>("MapCursor").Text = view.Map.Coordinates(p.X, p.Y) + "   Height " + (int)view.Map.HeightAt(p.X, p.Y) + "   " + view.Map.BiomeAt(p.X, p.Y)
                    + (mark != null ? "   " + mark.Name : at == null ? "" : "   " + at.Name + (at.Tier > 0 ? " (tier " + at.Tier + ")" : "")) + (extra == "" ? "" : ": " + extra);
            };
            if (server.Remote)
                foreach (string n in new[] { "MapPlayers", "MapOffline", "MapClaims", "MapSavePeople", "MapLive" }) { El<CheckBox>(n).IsChecked = false; El<CheckBox>(n).IsEnabled = false; }
        }

        public event Action LiveToggled;
        void LiveChanged()
        {
            El<StackPanel>("MapLiveBox").IsEnabled = Live;
            if (!Live) { things = new List<Thing>(); trails.Clear(); SetClock(""); if (follow != null) El<ComboBox>("MapFollow").SelectedIndex = 0; }
            if (LiveToggled != null) LiveToggled();
            RefreshLive();
            var t = Redraw();
        }
        // For taking screenshots of the tab in use.
        public void StartLive()
        {
            El<CheckBox>("MapLive").IsChecked = true; LiveChanged();
            if (El<ComboBox>("MapFollow").Items.Count > 1) El<ComboBox>("MapFollow").SelectedIndex = 1;
        }

        void FillFollow(List<Player> on)
        {
            var box = El<ComboBox>("MapFollow");
            var ids = new List<string> { null };
            ids.AddRange(on.Select(p => p.PlatformId));
            // Keep someone who drops out for a moment, so following resumes when they return.
            if (follow != null && !ids.Contains(follow)) ids.Add(follow);
            if (box.Items.Count == ids.Count && ids.SequenceEqual(box.Items.Cast<ComboBoxItem>().Select(i => (string)i.Tag))) return;
            var old = box.Items.Cast<ComboBoxItem>().Where(i => i.Tag != null).GroupBy(i => (string)i.Tag).ToDictionary(g => g.Key, g => (string)g.First().Content);
            filling = true;
            box.Items.Clear();
            foreach (string id in ids)
            {
                Player p = on.FirstOrDefault(x => x.PlatformId == id);
                box.Items.Add(new ComboBoxItem { Tag = id, Content = id == null ? "Nobody" : p != null ? p.Name : old[id] });
            }
            box.SelectedIndex = Math.Max(0, ids.IndexOf(follow));
            filling = false;
        }

        // Remembers up to about an hour of movement for each player while Live is on.
        void AddTrails(List<Player> on)
        {
            foreach (Player p in on.Where(p => p.HasPosition))
            {
                List<Point> t;
                if (!trails.TryGetValue(p.PlatformId, out t)) trails[p.PlatformId] = t = new List<Point>();
                Point c = view.Map.ToMap(p.X, p.Z);
                if (t.Count == 0 || (c - t[t.Count - 1]).Length >= 1) t.Add(c);
                if (t.Count > 1800) t.RemoveRange(0, 100);
            }
        }

        string UserData() { return server.Remote ? null : server.UserDataDir(log()); }

        // The world the server is using; a random world's real name is only in the log.
        string CurrentWorld()
        {
            return Worlds.Current(cfg("GameWorld"), log());
        }

        public async Task Opened()
        {
            if (loading || Saving) return;
            string ud = UserData(), cur = CurrentWorld();
            List<WorldFolder> found = await Task.Run(() => WorldMap.Find(server.Dir, ud));
            var box = El<ComboBox>("MapWorld");
            var old = box.SelectedItem as WorldFolder;
            filling = true;
            box.ItemsSource = found;
            WorldFolder pick = (Want == null ? null : found.FirstOrDefault(w => w.Path == Want)) ?? (old == null ? null : found.FirstOrDefault(w => w.Path == old.Path))
                ?? found.FirstOrDefault(w => w.Name.Equals(cur, StringComparison.OrdinalIgnoreCase));
            Want = null;
            box.SelectedItem = pick;
            filling = false;
            if (pick == null)
                Status(found.Count == 0 ? "No worlds found."
                    : server.Remote && cur != "" ? "The world \"" + cur + "\" is stored on the server PC. Open this app there to see it, or pick another world."
                    : "The server has not made its world yet. Start it once, or pick another world.");
            else await LoadWorld();
        }

        void Status(string t) { El<TextBlock>("MapStatus").Text = t; El<TextBlock>("MapStatus").Visibility = t == "" ? Visibility.Collapsed : Visibility.Visible; }

        async Task LoadWorld()
        {
            var w = El<ComboBox>("MapWorld").SelectedItem as WorldFolder;
            if (w == null || loading) return;
            string key = w.Path + File.GetLastWriteTimeUtc(Path.Combine(w.Path, "dtm.raw")).Ticks;
            if (key == worldKey) { ApplyEdits(); RefreshLive(); return; }
            loading = true; LoadError = null;
            El<ComboBox>("MapWorld").IsEnabled = false; El<Button>("MapSave").IsEnabled = false;
            Status("Loading " + w.Name + "...");
            try
            {
                string ud = UserData();
                view.Map = null; view.Ground = null; view.InvalidateVisual(); // free the old world first
                WorldMap m = await Task.Run(() => WorldMap.Load(w.Path, server.Dir, ud));
                m.Apply(edits.Get(m.Name));
                view.Map = m; worldKey = key; baseKey = null; trails.Clear();
                Pick(null, null);
                Status("");
                view.Fit();
            }
            catch (Exception e) { worldKey = null; LoadError = e; Status("Could not load this world: " + e.Message); }
            finally { loading = false; El<ComboBox>("MapWorld").IsEnabled = true; El<Button>("MapSave").IsEnabled = view.Map != null; }
            if (view.Map == null) return;
            RefreshLive();
            await Redraw();
            ShowSize();
        }

        MapOptions Read()
        {
            return new MapOptions
            {
                Style = (MapStyle)El<ComboBox>("MapStyleBox").SelectedIndex, Labels = (LabelMode)El<ComboBox>("MapLabels").SelectedIndex,
                TextScale = new[] { 0.8, 1, 1.5 }[El<ComboBox>("MapText").SelectedIndex],
                Shading = On("MapShade"), Water = On("MapWater"), Roads = On("MapRoads"), Buildings = On("MapBuildings"), Traders = On("MapTraders"), Grid = On("MapGrid"), Markers = On("MapMarkers"),
                Players = On("MapPlayers"), OfflinePlayers = On("MapOffline"), Claims = On("MapClaims"),
                Trails = Live && On("MapTrails"), Zombies = Live && On("MapZombies"), Animals = Live && On("MapAnimals"), Vehicles = Live && On("MapVehicles"), Drops = Live && On("MapDrops")
            };
        }

        bool drawing, again;
        async Task Redraw()
        {
            if (view.Map == null) return;
            if (drawing) { again = true; return; }
            drawing = true;
            try
            {
                do
                {
                    again = false;
                    MapOptions o = Read();
                    view.Options = o;
                    WorldMap m = view.Map;
                    if (m == null) return;
                    if (o.BaseKey() != baseKey)
                    {
                        int px = Math.Min(m.Size, 4096);
                        BitmapSource b = await Task.Run(() =>
                        {
                            var buf = new byte[px * px * 4];
                            m.RenderBase(buf, px, px, 0, 0, (double)m.Size / px, o);
                            BitmapSource r = BitmapSource.Create(px, px, 96, 96, PixelFormats.Bgr32, null, buf, px * 4);
                            r.Freeze();
                            return r;
                        });
                        if (view.Map != m) { again = true; continue; }
                        view.Ground = b; baseKey = o.BaseKey();
                    }
                    view.InvalidateVisual();
                } while (again);
            }
            finally { drawing = false; }
        }

        // Reads who is where. Cheap, so it runs whenever the player list updates.
        public void RefreshLive()
        {
            if (view.Map == null || server.Remote) return;
            bool current = view.Map.Name.Equals(CurrentWorld(), StringComparison.OrdinalIgnoreCase);
            int size;
            if (!int.TryParse(cfg("LandClaimSize"), out size)) size = 41;
            try { view.Live = current ? view.Map.ReadSave(Path.Combine(UserData(), "Saves", view.Map.Name, cfg("GameName"), "players.xml"), online(), size) : null; }
            catch (IOException) { }
            List<Player> on = online() ?? new List<Player>();
            if (Live && current && view.Live != null)
            {
                AddTrails(on);
                view.Live.Trails = trails.Values.Select(t => t.ToArray()).ToList();
                view.Live.Things = things;
            }
            FillFollow(on);
            Player f = follow == null ? null : on.FirstOrDefault(p => p.PlatformId == follow && p.HasPosition);
            if (f != null && current) view.Center(view.Map.ToMap(f.X, f.Z));
            view.InvalidateVisual();
        }

        // ------------------------------------------------ saving a picture
        Rect Area()
        {
            return El<ComboBox>("MapArea").SelectedIndex == 1 ? view.Visible() : new Rect(0, 0, view.Map.Size, view.Map.Size);
        }
        int LongSide() { return int.Parse((string)((ComboBoxItem)El<ComboBox>("MapSize").SelectedItem).Tag); }
        void ShowSize()
        {
            if (view.Map == null || Saving) return;
            Rect a = Area();
            double s = LongSide() / Math.Max(a.Width, a.Height);
            El<TextBlock>("MapSaveNote").Text = (int)Math.Round(a.Width * s) + " x " + (int)Math.Round(a.Height * s) + " pixels, " + s.ToString("0.##") + " per block";
        }

        async Task Save()
        {
            if (Saving) { saving.Cancel(); return; }
            if (view.Map == null) return;
            if (TestFile != null) { await SaveTo(TestFile); return; }
            var d = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save map image", Filter = "PNG image, best quality|*.png|JPEG image, smaller file|*.jpg", AddExtension = true,
                FileName = Regex.Replace(view.Map.Name, "[^\\w -]", "_") + " map", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
            };
            if (d.ShowDialog(window) != true) return;
            await SaveTo(d.FileName);
        }

        public async Task SaveTo(string file)
        {
            MapOptions o = Read();
            o.Legend = On("MapLegend");
            if (!On("MapSavePeople")) o.HidePeople();
            Rect area = Area();
            int px = LongSide();
            WorldMap m = view.Map;
            LiveData live = view.Live;
            var button = El<Button>("MapSave");
            var text = El<TextBlock>("MapSaveNote");
            saving = new CancellationTokenSource();
            CancellationToken cancel = saving.Token;
            button.Content = "Cancel";
            El<ComboBox>("MapWorld").IsEnabled = false;
            text.Text = "Drawing";
            string result = null;
            try
            {
                await OnStaThread(() => m.Export(file, area, px, o, live,
                    p => window.Dispatcher.BeginInvoke(new Action(() => { if (Saving) text.Text = p < 90 ? "Drawing, " + p + "%" : "Writing the file"; })), cancel));
                result = "Saved " + Path.GetFileName(file) + ", " + (new FileInfo(file).Length / 1048576.0).ToString("0.0") + " MB";
                note("Saved a map image: " + file);
            }
            catch (OperationCanceledException) { result = "Cancelled."; }
            catch (OutOfMemoryException) { result = "Not enough free memory for that size. Try a smaller one."; }
            catch (Exception e) { result = "Could not save the image: " + e.Message; }
            finally { saving = null; button.Content = "Save image"; El<ComboBox>("MapWorld").IsEnabled = true; GC.Collect(); }
            text.Text = result;
        }

        // WPF drawing needs its own kind of thread; this keeps the window responsive.
        static Task OnStaThread(Action a)
        {
            var t = new TaskCompletionSource<bool>();
            var th = new Thread(() =>
            {
                try { a(); t.SetResult(true); }
                catch (Exception e) { t.SetException(e); }
                finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.IsBackground = true;
            th.Priority = ThreadPriority.BelowNormal;
            th.Start();
            return t.Task;
        }
    }
}
