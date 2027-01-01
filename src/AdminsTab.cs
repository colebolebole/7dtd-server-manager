using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace SevenDaysManager
{
    // The Admins tab.
    public partial class Ui
    {
        string AdminFile()
        {
            string f = Cfg("AdminFileName");
            return Path.Combine(server.UserDataDir(log), "Saves", f == "" ? "serveradmin.xml" : f);
        }

        void SetUpAdmins()
        {
            ClickAsync("AddAdminBtn", AddAdmin);
            ClickAsync("RemoveAdminBtn", RemoveAdmin);
            // Picking someone fills the form, so changing their level is quick.
            El<DataGrid>("AdminsGrid").SelectionChanged += (s, e) =>
            {
                var a = El<DataGrid>("AdminsGrid").SelectedItem as AccessEntry;
                if (a == null || !a.Id.StartsWith("Steam_")) return;
                El<TextBox>("AdminId").Text = a.Id.Substring(6); El<TextBox>("AdminName").Text = a.Name; El<TextBox>("AdminLevel").Text = a.Level;
            };
            if (server.Remote) El<TextBlock>("AdminStatus").Text = "Open the app on the server PC to see and change admins.";
        }

        void LoadAccess()
        {
            if (server.Remote) return;
            List<AccessEntry> all = AccessEntry.Load(AdminFile());
            El<DataGrid>("AdminsGrid").ItemsSource = all.Where(a => a.Kind == "Admin").ToList();
            El<DataGrid>("BansGrid").ItemsSource = all.Where(a => a.Kind == "Banned").ToList();
        }

        async Task AddAdmin()
        {
            int level;
            if (!int.TryParse(El<TextBox>("AdminLevel").Text.Trim(), out level)) level = -1;
            string who = await SetAdmin(El<TextBox>("AdminId").Text, El<TextBox>("AdminName").Text, level);
            Note("Made " + who + " an admin, level " + level);
            El<TextBlock>("AdminStatus").Text = who + " is now an admin with level " + level + ".";
            El<TextBox>("AdminId").Clear(); El<TextBox>("AdminName").Clear(); El<TextBox>("AdminLevel").Text = "0";
        }
        // Returns what to call them.
        async Task<string> SetAdmin(string steam, string name, int level)
        {
            string id = "Steam_" + AdminList.SteamId(steam);
            name = Clean(name);
            if (level < 0 || level > 1000) throw new UserError("Level must be a whole number from 0 to 1000.");
            await ChangeAdmin("admin add " + id + " " + level + (name == "" ? "" : " \"" + name + "\""),
                f => AdminList.Add(f, id, name, level),
                l => l.Any(a => a.Id == id && a.Level == level.ToString()));
            return name == "" ? id : name;
        }
        async Task DropAdmin(string id)
        {
            if (!Regex.IsMatch(id, "^\\w+$")) throw new UserError("That ID has unexpected characters. Remove it in serveradmin.xml.");
            await ChangeAdmin("admin remove " + id, f => AdminList.Remove(f, id), l => !l.Any(x => x.Id == id));
        }

        async Task RemoveAdmin()
        {
            var a = El<DataGrid>("AdminsGrid").SelectedItem as AccessEntry;
            if (a == null) throw new UserError("Select an admin in the list first.");
            string who = a.Name == "" ? a.Id : a.Name;
            if (!Ask("Remove admin rights from " + who + "?")) return;
            await DropAdmin(a.Id);
            Note("Removed admin " + who);
            El<TextBlock>("AdminStatus").Text = who + " is no longer an admin.";
            El<TextBox>("AdminId").Clear(); El<TextBox>("AdminName").Clear(); El<TextBox>("AdminLevel").Text = "0";
        }

        // A running server applies the command at once and writes the file itself. With it stopped, the file is
        // changed directly. Either way the file is read back to make sure it worked.
        async Task ChangeAdmin(string command, Action<string> edit, Func<List<AccessEntry>, bool> done)
        {
            server.RequireLocal();
            string file = AdminFile();
            if (telnet.Connected) telnet.Send(command);
            else
            {
                using (var p = server.FindProcess())
                    if (p != null) throw new UserError("The server is not accepting commands right now. Try again when it has finished starting, or stop it first.");
                AdminList.Backup(file, BackupRoot);
                edit(file);
            }
            for (int i = 0; i < 20; i++)
            {
                try { if (done(AccessEntry.Load(file).Where(a => a.Kind == "Admin").ToList())) { LoadAccess(); return; } }
                catch (IOException) { } catch (System.Xml.XmlException) { } // the server is writing it
                await Task.Delay(300);
            }
            LoadAccess();
            throw new UserError("The server did not confirm the change. Look at the Console tab for its answer.");
        }
    }
}
