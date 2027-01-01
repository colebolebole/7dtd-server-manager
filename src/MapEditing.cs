using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SevenDaysManager
{
    // Changing names and icons on the Map tab, and adding markers.
    public partial class MapTab
    {
        readonly MapEditStore edits;
        Action<Point> onPick;      // what the next click on the map does

        void SetUpEditing()
        {
            edits.Changed += w => window.Dispatcher.BeginInvoke(new Action(ApplyEdits));
            El<Button>("MapAdd").Click += (s, e) => { if (onPick != null) Pick(null, null); else Pick(AddMarker, "Click the map where the marker should go. Press Esc to cancel."); };
            El<CheckBox>("MapMarkers").Click += async (s, e) => await Redraw();
            view.Clicked += p => { Action<Point> a = onPick; if (a == null) return; Pick(null, null); Try(() => a(p)); };
            view.Cancelled += () => Pick(null, null);
            view.Menu += ShowMenu;
        }

        void Try(Action a)
        {
            try { a(); }
            catch (Exception e) { MessageBox.Show(window, e.Message, window.Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        void Pick(Action<Point> then, string say)
        {
            onPick = then;
            view.Cursor = then == null ? null : Cursors.Cross;
            El<Button>("MapAdd").Content = then == null ? "Add marker" : "Cancel";
            El<TextBlock>("MapCursor").Text = say ?? "";
            if (then != null) view.Focus();
        }

        void ApplyEdits()
        {
            if (view.Map == null) return;
            view.Map.Apply(edits.Get(view.Map.Name));
            view.InvalidateVisual();
        }

        // ------------------------------------------------ what is under the mouse
        MapMarker MarkerAt(Point p)
        {
            double r = 13 * view.Options.TextScale / view.Scale;
            return !view.Options.Markers ? null : view.Map.Markers.LastOrDefault(m => (view.Map.ToMap(m.X, m.Z) - p).Length <= r);
        }
        Poi PlaceAt(Point p)
        {
            double r = 11 * view.Options.TextScale / view.Scale;
            Func<Poi, bool> shown = x => !x.Hidden && (x.Trader ? view.Options.Traders : view.Options.Buildings);
            return view.Map.Pois.FirstOrDefault(x => shown(x) && (x.Trader || x.Icon != "") && (new Point(x.U + x.W / 2, x.V + x.H / 2) - p).Length <= r)
                ?? view.Map.Pois.Where(x => shown(x) && p.X >= x.U && p.X < x.U + x.W && p.Y >= x.V && p.Y < x.V + x.H).OrderBy(x => x.W * x.H).FirstOrDefault();
        }

        void ShowMenu(Point p)
        {
            Pick(null, null);
            string world = view.Map.Name;
            var menu = new ContextMenu();
            Action<string, Action> add = (t, a) => { var i = new MenuItem { Header = new TextBlock { Text = t } }; AutomationProperties.SetName(i, t); i.Click += (s, e) => Try(a); menu.Items.Add(i); };
            MapMarker m = MarkerAt(p);
            Poi at = m == null ? PlaceAt(p) : null;
            if (m != null)
            {
                add("Edit " + m.Name, () => EditMarker(m));
                add("Move " + m.Name, () => Pick(q => { Point g = view.Map.ToGame(q); edits.SaveMarker(world, With(m, g), view.Map.Size); }, "Click the new spot for " + m.Name + ". Press Esc to cancel."));
                add("Delete " + m.Name, () =>
                {
                    if (MessageBox.Show(window, "Delete the marker " + m.Name + "?", window.Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK) edits.DeleteMarker(world, m.Id);
                });
                menu.Items.Add(new Separator());
            }
            else if (at != null)
            {
                add("Change name or icon of " + at.Name, () => EditPlace(at));
                add("Hide " + at.Name, () => edits.SavePlace(world, new PlaceEdit { Key = at.Key, Name = at.Name == at.Original ? "" : at.Name, Icon = at.Icon, Color = at.Color, Note = at.Note, Hidden = true }));
                if (at.Edited) add("Go back to the original (" + at.Original + ")", () => edits.SavePlace(world, new PlaceEdit { Key = at.Key }));
                menu.Items.Add(new Separator());
            }
            if (p.X >= 0 && p.Y >= 0 && p.X < view.Map.Size && p.Y < view.Map.Size) add("Add a marker here", () => AddMarker(p));
            int hidden = view.Map.Pois.Count(x => x.Hidden);
            if (hidden > 0) add("Show hidden places (" + hidden + ")", () => edits.UnhideAll(world));
            if (menu.Items.Count == 0) return;
            menu.PlacementTarget = view;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
        }

        static MapMarker With(MapMarker m, Point g) { return new MapMarker { Id = m.Id, Name = m.Name, Icon = m.Icon, Color = m.Color, Note = m.Note, Private = m.Private, X = g.X, Z = g.Y }; }

        void AddMarker(Point p)
        {
            if (p.X < 0 || p.Y < 0 || p.X > view.Map.Size || p.Y > view.Map.Size) throw new UserError("That spot is outside the map.");
            EditMarker(With(new MapMarker(), view.Map.ToGame(p)));
        }

        // ------------------------------------------------ the form
        class Form
        {
            public readonly StackPanel Panel = new StackPanel();
            public readonly TextBox Name = new TextBox { MaxLength = 60, Padding = new Thickness(6, 5, 6, 5), Margin = new Thickness(0, 4, 0, 12) };
            public readonly ComboBox Icon = new ComboBox { Margin = new Thickness(0, 4, 0, 12) }, Color = new ComboBox { Margin = new Thickness(0, 4, 0, 12) };
            public readonly TextBox Note = new TextBox { MaxLength = 300, TextWrapping = TextWrapping.Wrap, MinHeight = 54, VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(6, 5, 6, 5), Margin = new Thickness(0, 4, 0, 14) };

            public Form(string name, string icon, string color, string note, bool original)
            {
                Name.Text = name; Note.Text = note;
                if (original) Icon.Items.Add(new ComboBoxItem { Tag = "", Content = "Original" });
                foreach (string[] i in MapIcons.All)
                    Icon.Items.Add(Item(i[0], i[1], new Path { Data = Geometry.Parse(i[2]), Fill = Brushes.Black, Width = 18, Height = 18, Stretch = Stretch.Uniform }));
                foreach (string[] c in MapIcons.Colors)
                    Color.Items.Add(Item(c[0], c[1], new Ellipse { Width = 16, Height = 16, Stroke = Brushes.Gray, Fill = new SolidColorBrush(WorldMap.ParseColor(c[0])) }));
                Select(Icon, icon); Select(Color, color == "" ? MapIcons.DefaultColor : color);
                Row("Name", Name); Row("Icon", Icon); Row("Icon color", Color); Row("Note (optional)", Note);
            }
            static ComboBoxItem Item(string tag, string text, UIElement picture)
            {
                var p = new StackPanel { Orientation = Orientation.Horizontal };
                p.Children.Add(picture); p.Children.Add(new TextBlock { Text = text, Margin = new Thickness(10, 0, 0, 0) });
                var i = new ComboBoxItem { Tag = tag, Content = p };
                AutomationProperties.SetName(i, text);
                return i;
            }
            static void Select(ComboBox b, string tag) { b.SelectedIndex = Math.Max(0, b.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => (string)i.Tag == tag)); }
            public static string Tag(ComboBox b) { return (string)((ComboBoxItem)b.SelectedItem).Tag; }
            void Row(string label, Control c)
            {
                Panel.Children.Add(new TextBlock { Text = label }); Panel.Children.Add(c);
                AutomationProperties.SetName(c, label);
            }
        }

        void EditMarker(MapMarker m)
        {
            string world = view.Map.Name;
            int size = view.Map.Size;
            var f = new Form(m.Name, m.Icon, m.Color, m.Note, false);
            var hide = new CheckBox { Content = "Private: leave out of shared pictures and the visitors' web map", IsChecked = m.Private, Margin = new Thickness(0, 0, 0, 14) };
            f.Panel.Children.Add(hide);
            Window w = Ui.Dialog(window, m.Id == "" ? "Add a marker" : "Edit marker", f.Panel, "Save", () => edits.SaveMarker(world, new MapMarker
            {
                Id = m.Id, X = m.X, Z = m.Z, Name = f.Name.Text, Icon = Form.Tag(f.Icon), Color = Form.Tag(f.Color), Note = f.Note.Text, Private = hide.IsChecked == true
            }, size));
            w.Loaded += (s, e) => { f.Name.Focus(); f.Name.SelectAll(); };
            w.ShowDialog();
        }

        void EditPlace(Poi p)
        {
            string world = view.Map.Name;
            var f = new Form(p.Name, p.Icon, p.Color, p.Note, true);
            Window w = Ui.Dialog(window, "Change " + p.Original, f.Panel, "Save", () =>
            {
                string icon = Form.Tag(f.Icon), name = f.Name.Text.Trim();
                edits.SavePlace(world, new PlaceEdit { Key = p.Key, Name = name == p.Original ? "" : name, Icon = icon, Color = icon == "" ? "" : Form.Tag(f.Color), Note = f.Note.Text });
            });
            w.Loaded += (s, e) => { f.Name.Focus(); f.Name.SelectAll(); };
            w.ShowDialog();
        }
    }
}
