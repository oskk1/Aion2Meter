using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;

namespace Aion2Meter
{
    internal sealed class Options
    {
        public bool Demo, ListIfaces, Stats, SelfTest, DetectRelays, Help;
        public string Pcap, OpcodesFile, Me;
        public int Port = Settings.DefaultPort;
        public List<string> Ifaces = new List<string>();

        static string Arg(string[] a, ref int i) => i + 1 < a.Length ? a[++i] : "";

        public static Options Parse(string[] a)
        {
            var o = new Options();
            for (int i = 0; i < a.Length; i++)
            {
                switch (a[i].ToLowerInvariant())
                {
                    case "--demo": o.Demo = true; break;
                    case "--selftest": o.SelfTest = true; break;
                    case "--list-ifaces": o.ListIfaces = true; break;
                    case "--detect-relays": o.DetectRelays = true; break;
                    case "--stats": o.Stats = true; break;
                    case "--help": case "-h": case "/?": o.Help = true; break;
                    case "--pcap": o.Pcap = Arg(a, ref i); break;
                    case "--opcodes": o.OpcodesFile = Arg(a, ref i); break;
                    case "--me": o.Me = Arg(a, ref i); break;
                    case "--iface": o.Ifaces.Add(Arg(a, ref i)); break;
                    case "--port":
                        if (int.TryParse(Arg(a, ref i), out int p)) o.Port = p;
                        break;
                }
            }
            return o;
        }
    }

    public static class Program
    {
        static readonly string Usage =
            "Aion2Meter - passive DPS meter overlay\n\n" +
            "  --demo             fake party data (no Npcap needed)\n" +
            "  --selftest         run the built-in decoder tests\n" +
            "  --me NAME          your character name (outlined row)\n" +
            "  --port N           game server port (default " + Settings.DefaultPort + ")\n" +
            "  --detect-relays    find the game on any TCP flow (ExitLag / VPN)\n" +
            "  --iface TEXT       only capture adapters whose name contains TEXT (repeatable)\n" +
            "  --list-ifaces      show adapter names\n" +
            "  --pcap FILE        replay a .pcap / .pcapng capture\n" +
            "  --opcodes FILE     JSON opcode overrides, e.g. {\"hit\": [\"0438\"]}\n" +
            "  --stats            write opcode counts to stats.txt every 5 s\n\n" +
            "Hotkeys: Ctrl+Alt+" + Settings.HotkeyLock + " lock/unlock, Ctrl+Alt+" + Settings.HotkeyReset +
            " reset, Ctrl+Alt+" + Settings.HotkeyHide + " hide/show";

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                return Run(Options.Parse(args));
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "Aion2Meter crashed");
                return 1;
            }
        }

        static int Run(Options o)
        {
            if (o.Help) { MessageBox.Show(Usage, "Aion2Meter"); return 0; }
            if (o.SelfTest)
            {
                var (text, failed) = SelfTest.Run();
                MessageBox.Show(text, "Aion2Meter self-test");
                return failed;
            }
            if (o.ListIfaces)
            {
                MessageBox.Show(CaptureService.ListAdapters(), "Capture adapters");
                return 0;
            }

            var meter = new Meter();
            var status = new Status { Port = o.Port };
            Func<int, bool> isMe = k => false;
            CaptureService capture = null;
            var stop = new ManualResetEvent(false);

            if (o.Demo)
            {
                status.Demo = true;
                StartDemo(meter, stop);
            }
            else
            {
                var combat = new Combat(meter, Combat.LoadOpcodes(o.OpcodesFile), status, o.Me);
                meter.Labeler = combat.Label;
                meter.Classer = combat.ClassOf;
                isMe = combat.IsMe;

                var table = new FlowTable(combat, o.Port, o.DetectRelays, status);
                string bpf = o.DetectRelays ? "tcp" : "tcp and src port " + o.Port;
                capture = new CaptureService(table, status, o.Ifaces, bpf);
                var cap = capture;
                new Thread(() =>
                {
                    if (o.Pcap != null) cap.Replay(o.Pcap);
                    else cap.StartLive();
                }) { IsBackground = true, Name = "capture" }.Start();

                if (o.Stats)
                {
                    string file = Path.Combine(AppContext.BaseDirectory, "stats.txt");
                    new Thread(() =>
                    {
                        while (!stop.WaitOne(5000))
                        {
                            try { File.WriteAllText(file, combat.DumpStats() + Environment.NewLine); }
                            catch (Exception) { }
                        }
                    }) { IsBackground = true, Name = "stats" }.Start();
                }
            }

            var app = new Application();
            var window = new OverlayWindow(meter, status, isMe);
            app.Run(window);

            stop.Set();
            if (capture != null) capture.Stop();
            return 0;
        }

        static void StartDemo(Meter meter, ManualResetEvent stop)
        {
            var names = new Dictionary<int, string> { { 1, "Kaelen" }, { 2, "Mirael" }, { 3, "Torvik" }, { 4, "Sylra" } };
            var classes = new Dictionary<int, int> { { 1, 12 }, { 2, 17 }, { 3, 15 }, { 4, 14 } };
            var power = new Dictionary<int, double> { { 1, 1.0 }, { 2, 0.8 }, { 3, 0.65 }, { 4, 0.5 } };
            meter.Labeler = k => names.TryGetValue(k, out string n) ? n : "#" + k;
            meter.Classer = k => classes.TryGetValue(k, out int c) ? c : 0;

            new Thread(() =>
            {
                var rnd = new Random();
                while (!stop.WaitOne(150))
                {
                    foreach (var kv in power)
                    {
                        if (rnd.NextDouble() < 0.45)
                        {
                            meter.Add(new DamageEvent
                            {
                                Ts = Meter.Now(),
                                Source = kv.Key,
                                Amount = (long)((800 + rnd.NextDouble() * 1400) * kv.Value),
                                Crit = rnd.NextDouble() < 0.3
                            });
                        }
                    }
                }
            }) { IsBackground = true, Name = "demo" }.Start();
        }
    }
}
