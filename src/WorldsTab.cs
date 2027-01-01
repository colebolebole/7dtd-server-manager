using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace SevenDaysManager
{
    // The Worlds tab.
    public partial class Ui
    {
        CancellationTokenSource making;
        bool listing;

        string WorldData() { return server.Remote ? null : server.UserDataDir(log); }
        WorldItem PickedWorld()
        {
            var w = El<DataGrid>("WorldsGrid").SelectedItem as WorldItem;
            if (w == null) throw new UserError("Select a world first.");
            return w;
        }

        void SetUpWorlds()
        {
            var size = El<ComboBox>("NewSize");
            foreach (int s in WorldMaker.Sizes) size.Items.Add(new ComboBoxItem { Content = s + " x " + s, Tag = s });
            size.SelectedIndex = 0;
            El<TextBox>("NewSeed").Text = WorldMaker.RandomSeed();
            Click("RandomSeedBtn", () => El<TextBox>("NewSeed").Text = WorldMaker.RandomSeed());
            ClickAsync("MakeWorldBtn", MakeWorld);
            ClickAsync("UseWorldBtn", UseWorld);
            Click("ShowWorldBtn", () => { map.Want = PickedWorld().Path; GoTo("Map"); });
            ClickAsync("RenameWorldBtn", async () =>
            {
                WorldItem w = PickedWorld();
                if (!w.Generated) throw new UserError("Worlds that come with the game or a mod cannot be renamed.");
                server.RequireStopped("rename a world");
                string n = Prompt("Rename " + w.Name, "New name. Its saved games move with it.", w.Name);
                if (n == null || n.Trim() == w.Name) return;
                Worlds.Rename(server, WorldData(), w, n, BackupRoot);
                edits.Rename(w.Name, n.Trim());
                Note("Renamed world " + w.Name + " to " + n.Trim());
                LoadConfig(); await LoadWorlds();
            });
            ClickAsync("DeleteWorldBtn", async () =>
            {
                WorldItem w = PickedWorld();
                if (!w.Generated) throw new UserError("Worlds that come with the game or a mod cannot be deleted.");
                if (w.Current) throw new UserError("The server is set to use this world. Switch it to another one first.");
                bool? saves = AskDelete(w);
                if (saves == null) return;
                try { Worlds.Delete(server, WorldData(), w, saves.Value, running ? log.World : null, new WindowInteropHelper(Window).Handle); Note("Deleted world " + w.Name); }
                finally { var t = LoadWorlds(); }
                await Task.Yield();
            });
            ClickAsync("ExportWorldBtn", async () =>
            {
                WorldItem w = PickedWorld();
                var d = new Microsoft.Win32.SaveFileDialog { Title = "Export world", Filter = "Zip file|*.zip", FileName = w.Name, AddExtension = true };
                if (d.ShowDialog(Window) != true) return;
                await Busy("Exporting world", () => Task.Run(() => Worlds.Export(w, d.FileName)));
                Note("Exported " + w.Name); Info("Exported to " + d.FileName);
            });
            ClickAsync("ImportWorldBtn", async () =>
            {
                var d = new Microsoft.Win32.OpenFileDialog { Title = "Import world", Filter = "Zip file|*.zip" };
                if (d.ShowDialog(Window) != true) return;
                string data = WorldData(), n = null;
                await Busy("Importing world", async () => n = await Task.Run(() => Worlds.Import(server, data, d.FileName)));
                Note("Imported world " + n);
                await LoadWorlds();
            });
            Click("OpenWorldsBtn", () =>
            {
                string d = Path.Combine(WorldData(), "GeneratedWorlds");
                Directory.CreateDirectory(d);
                Process.Start("explorer.exe", "\"" + d + "\"");
            });
            if (server.Remote)
            {
                foreach (string b in new[] { "MakeWorldBtn", "RenameWorldBtn", "DeleteWorldBtn", "ImportWorldBtn", "OpenWorldsBtn" }) El<Button>(b).IsEnabled = false;
                El<TextBlock>("WorldNote").Text = "Only worlds that come with the game are listed here. Open the app on the server PC to see or create others.";
            }
            else
            {
                string data = WorldData();
                Task.Run(() => WorldMaker.CleanLeftovers(data));
            }
        }

        void GoTo(string tab)
        {
            var tabs = El<TabControl>("Tabs");
            tabs.SelectedItem = tabs.Items.Cast<TabItem>().First(t => (string)t.Header == tab);
        }

        async Task LoadWorlds()
        {
            if (listing) return;
            listing = true;
            try
            {
                string data = WorldData(), cur = Worlds.Current(server.Config.Get("GameWorld") ?? "", log);
                List<WorldItem> l = await Task.Run(() => Worlds.List(server.Dir, data, cur));
                var g = El<DataGrid>("WorldsGrid");
                var old = g.SelectedItem as WorldItem;
                g.ItemsSource = l;
                if (old != null) g.SelectedItem = l.FirstOrDefault(w => w.Path == old.Path);
            }
            finally { listing = false; }
        }

        async Task UseWorld()
        {
            WorldItem w = PickedWorld();
            string now = server.Config.Get("GameName");
            string game = AskSave(w, w.SaveNames.Contains(now) || w.SaveNames.Count == 0 ? now : w.SaveNames[0]);
            if (game == null) return;
            await Switch(w.Name, game, true);
        }

        // Writes the choice to serverconfig.xml and offers the restart it needs.
        async Task Switch(string world, string game, bool offerRestart)
        {
            if (Changed().Count > 0) throw new UserError("Save or discard your changes on the Settings tab first.");
            Worlds.Apply(server, world, game, BackupRoot);
            if (running) restartNeeded = true;
            Note("Set the server to use " + world);
            LoadConfig();
            await LoadWorlds();
            El<TextBlock>("MakeStatus").Text = "The server will use " + world + " the next time it starts.";
            if (offerRestart && running && !server.Remote && Ask("The server is set to use " + world + ".\n\nRestart it now? Anyone playing will be disconnected. The current world is saved first.")) await Restart(true);
        }

        async Task MakeWorld()
        {
            if (making != null) { if (Ask("Stop making this world?") && making != null) making.Cancel(); return; }
            string seed = El<TextBox>("NewSeed").Text, name = El<TextBox>("NewName").Text, data = WorldData();
            int size = (int)((ComboBoxItem)El<ComboBox>("NewSize").SelectedItem).Tag;
            bool use = El<CheckBox>("NewUse").IsChecked == true;
            double free = WorldMaker.FreeMemoryGb(), need = WorldMaker.MemoryNeededGb(size);
            if (free < need && !Ask("Making a world this size needs about " + need + " GB of free memory, and this PC has " + free.ToString("0.0") + " GB."
                + (running ? " The game server could slow down or crash." : "") + "\n\nMake it anyway?")) return;
            var button = El<Button>("MakeWorldBtn");
            var status = El<TextBlock>("MakeStatus");
            making = new CancellationTokenSource();
            CancellationToken cancel = making.Token;
            button.Content = "Cancel";
            DateTime start = DateTime.Now;
            string made = null, step = "", result;
            var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            Action show = () => { TimeSpan t = DateTime.Now - start; status.Text = step + "  (" + (int)t.TotalMinutes + ":" + t.Seconds.ToString("00") + ")"; };
            clock.Tick += (s, e) => show();
            clock.Start();
            try
            {
                made = await Task.Run(() => WorldMaker.Make(server, data, seed, size, name, p => Window.Dispatcher.BeginInvoke(new Action(() => step = p)), cancel));
                result = "Made " + made + ".";
                Note("Made world " + made + " (seed " + seed.Trim() + ", " + size + ")");
                El<TextBox>("NewSeed").Text = WorldMaker.RandomSeed(); El<TextBox>("NewName").Clear();
            }
            catch (OperationCanceledException) { result = "Cancelled."; }
            catch (Exception e) { result = "Could not make the world. " + e.Message; Note("Could not make a world"); }
            finally { clock.Stop(); making = null; button.Content = "Create world"; }
            status.Text = result;
            await LoadWorlds();
            if (made == null) return;
            var g = El<DataGrid>("WorldsGrid");
            g.SelectedItem = g.Items.Cast<WorldItem>().FirstOrDefault(w => w.Name == made);
            if (!use) return;
            try { await Switch(made, server.Config.Get("GameName"), false); }
            catch (UserError e) { status.Text = result + " It is not in use yet: " + e.Message; return; }
            status.Text = result + " The server will use it the next time it starts.";
        }

        // ------------------------------------------------ dialogs
        Window Dialog(string title, UIElement body, string okText, Action onOk) { return Dialog(Window, title, body, okText, onOk); }

        // If onOk throws, the message is shown and the window stays open.
        internal static Window Dialog(Window owner, string title, UIElement body, string okText, Action onOk)
        {
            var ok = new Button { Content = okText, IsDefault = true, MinWidth = 90, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
            var no = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Padding = new Thickness(12, 6, 12, 6) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok); buttons.Children.Add(no);
            var p = new StackPanel { Margin = new Thickness(18) };
            p.Children.Add(body); p.Children.Add(buttons);
            var w = new Window { Title = title, Content = p, Owner = owner, Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = owner.FontFamily, FontSize = 14 };
            ok.Click += (s, e) =>
            {
                try { if (onOk != null) onOk(); }
                catch (Exception x) { MessageBox.Show(w, x.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                w.DialogResult = true;
            };
            return w;
        }

        string AskSave(WorldItem w, string def)
        {
            var box = new ComboBox { IsEditable = true, Text = def, ItemsSource = w.SaveNames, Margin = new Thickness(0, 6, 0, 14) };
            System.Windows.Automation.AutomationProperties.SetName(box, "Saved game");
            var p = new StackPanel();
            p.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                Text = "Your current world and its saved games stay as they are, so you can switch back." });
            p.Children.Add(new TextBlock { Text = w.SaveNames.Count == 0 ? "Saved game name" : "Saved game. Pick one to continue it, or type a new name to start over.", TextWrapping = TextWrapping.Wrap });
            p.Children.Add(box);
            string r = null;
            return Dialog("Use " + w.Name, p, "Use this world", () => r = box.Text).ShowDialog() == true ? r : null;
        }

        // Null = cancelled, otherwise whether to delete the saved games too.
        bool? AskDelete(WorldItem w)
        {
            var saves = new CheckBox { Content = "Also delete its saved games: " + w.Saves, Margin = new Thickness(0, 0, 0, 14) };
            var p = new StackPanel();
            p.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), Text = "Move " + w.Name + " to the Recycle Bin?" });
            if (w.SaveNames.Count > 0) p.Children.Add(saves);
            return Dialog("Delete world", p, "Delete", null).ShowDialog() == true ? saves.IsChecked == true : (bool?)null;
        }
    }
}
