// Stands in for 7DaysToDieServer.exe in tests: writes a log and answers the command port.
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

static class FakeServer
{
    static StreamWriter log;
    static int step;
    static readonly object gate = new object();
    static void Log(string s)
    {
        lock (gate) { log.WriteLine(DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") + " 1.000 INF " + s); log.Flush(); }
    }
    static void Main(string[] a)
    {
        string dir = AppDomain.CurrentDomain.BaseDirectory;
        string path = a[Array.IndexOf(a, "-logfile") + 1];
        log = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite));
        Log("Version: V 3.5.0 (b16) Compatibility Version: V 3.5.0, Build: WindowsPlayer 64 Bit");
        Log("[SaveDataUtils] UserGameDataDir: " + Path.Combine(dir, "userdata"));
        int port = int.Parse(File.ReadAllText(Path.Combine(dir, "fakeport.txt")));
        string pwFile = Path.Combine(dir, "fakepassword.txt");
        string pw = File.Exists(pwFile) ? File.ReadAllText(pwFile) : "";
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        Thread.Sleep(1500);
        Log("StartGame done");
        Log("Time: 0.50m FPS: 39.80 Heap: 1201.5MB Max: 1201.5MB Chunks: 0 CGO: 0 Ply: 2 Zom: 0");
        while (true)
        {
            TcpClient c = l.AcceptTcpClient();
            var t = new Thread(() => { try { Serve(c, pw, dir); } catch (IOException) { } });
            t.IsBackground = true;
            t.Start();
        }
    }
    static void Serve(TcpClient c, string pw, string dir)
    {
        NetworkStream s = c.GetStream();
        var r = new StreamReader(s);
        Action<string> w = x => { byte[] b = Encoding.UTF8.GetBytes(x); s.Write(b, 0, b.Length); };
        if (pw != "")
        {
            w("Please enter password:\r\n");
            while (r.ReadLine() != pw) w("Password incorrect, please enter password:\r\n");
            w("Logon successful.\r\n\r\n");
        }
        w("*** Connected with 7DTD server.\r\n*** Server version: V 3.5.0\r\n\r\nPress 'help' to get a list of all commands. Press 'exit' to end session.\r\n\r\n");
        string cmd;
        while ((cmd = r.ReadLine()) != null)
        {
            File.AppendAllText(Path.Combine(dir, "commands.txt"), cmd + "\r\n");
            Log("Executing command '" + cmd + "' by Telnet from 127.0.0.1:5000");
            if (cmd == "lp")
            {
                step++;
                w("1. id=171, Mara, the Builder, pos=(" + (-60 + step * 6) + ".5, 60.0, " + (40 + step % 2 * 5) + ".0), rot=(0.0, 0.0, 0.0), remote=True, health=100, deaths=2, zombies=48, players=0, score=46, level=12, pltfmid=Steam_76561190000000001, crossid=EOS_1, ip=10.0.0.2, ping=23\r\n");
                w("2026-12-31T10:00:00 5.000 INF a log line arriving in the middle\r\n");
                w("2. id=172, Dex, pos=(1.0, 6.0, 5.0), rot=(0.0, 0.0, 0.0), remote=True, health=80, deaths=5, zombies=112, players=0, score=9, level=21, pltfmid=Steam_76561190000000002, crossid=EOS_2, ip=10.0.0.3, ping=41\r\n");
                w("Total of 2 in the game\r\n");
            }
            else if (cmd == "le")
            {
                w("1. id=171, [type=EntityPlayer, name=Mara, the Builder, id=171], pos=(10.0, 60.0, 5.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=True, dead=False, health=100\r\n");
                for (int i = 0; i < 6; i++) w((i + 2) + ". id=" + (300 + i) + ", [type=EntityZombie, name=zombieArlene, id=" + (300 + i) + "], pos=(" + (-90 + i * 35) + ".0, 60.0, " + (90 - i * 22) + ".0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=" + (i == 5) + ", health=90\r\n");
                w("8. id=400, [type=EntityVJeep, name=vehicle4x4Truck, id=400], pos=(60.0, 60.0, 10.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=False, health=900\r\n");
                w("9. id=401, [type=EntitySupplyCrate, name=sc_General, id=401], pos=(-20.0, 60.0, -60.0), rot=(0.0, 0.0, 0.0), lifetime=1190.0, remote=False, dead=False\r\n");
                w("10. id=402, [type=EntityVulture, name=animalZombieVulture, id=402], pos=(-20.0, 90.0, 60.0), rot=(0.0, 0.0, 0.0), lifetime=float.Max, remote=False, dead=False, health=40\r\n");
                w("Total of 10 in the game\r\n");
            }
            else if (cmd == "gettime") w("Day 7, 14:32\r\n");
            else if (cmd == "saveworld") w("World saved\r\n");
            else if (cmd == "crash") Environment.Exit(3);
            else if (cmd == "shutdown") { Log("Preparing quit"); Thread.Sleep(500); Log("OnApplicationQuit"); Environment.Exit(0); }
            else w("ok: " + cmd + "\r\n");
        }
    }
}
