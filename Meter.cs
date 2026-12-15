using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Aion2Meter
{
    public sealed class DamageEvent
    {
        public double Ts;        // unix seconds
        public int Source;       // player key (entity id, or -1 for summons with no known owner)
        public uint Skill;
        public long Amount;
        public bool Crit;
    }

    public sealed class MeterRow
    {
        public int Key;
        public string Label;
        public long Total;
        public double Dps, Pct, CritRate;
        public int Cls;          // class code 11..19, or 0 if unknown
    }

    /// <summary>Capture / decoder state shown in the overlay footer.</summary>
    public sealed class Status
    {
        public int Port = 13328;
        public volatile int Flows;
        public volatile bool Synced;
        public int Hits, Bad;
        public volatile string Error = "";
        public volatile string Note = "";
        public bool Demo;

        public string Text()
        {
            if (!string.IsNullOrEmpty(Error)) return Error;
            if (Demo) return "demo mode (fake data)";
            if (!string.IsNullOrEmpty(Note)) return Note;
            if (Flows == 0) return "waiting for AION2 traffic (port " + Port + ")...";
            if (Bad > 20 && Bad > Hits) return "decoder mismatch - game patched? (see --stats)";
            if (Hits == 0) return "connected - hit something";
            return "live - " + Hits + " hits";
        }
    }

    /// <summary>DPS maths only: no UI and no network, so it is easy to test.</summary>
    public sealed class Meter
    {
        const double IdleReset = Settings.IdleResetSeconds;     // seconds with no hit before the meter clears
        const double IdleFreeze = Settings.IdleFreezeSeconds;   // after this long idle the fight clock stops running

        readonly object sync = new object();
        readonly Dictionary<int, long> totals = new Dictionary<int, long>();
        readonly Dictionary<int, int> hits = new Dictionary<int, int>();
        readonly Dictionary<int, int> crits = new Dictionary<int, int>();
        double start, last;
        bool hasStart, boundary;

        public Func<int, string> Labeler = k => "#" + k;
        public Func<int, int> Classer = k => 0;

        public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        void Clear()
        {
            totals.Clear(); hits.Clear(); crits.Clear();
            hasStart = false;
            boundary = false;
        }

        public void Reset() { lock (sync) Clear(); }

        /// <summary>E.g. a map load: the next hit starts a new fight.</summary>
        public void MarkBoundary() { lock (sync) boundary = true; }

        public void Add(DamageEvent ev)
        {
            lock (sync)
            {
                if (boundary || (hasStart && ev.Ts - last > IdleReset)) Clear();
                if (!hasStart) { hasStart = true; start = ev.Ts; }
                last = ev.Ts;
                totals.TryGetValue(ev.Source, out long t); totals[ev.Source] = t + ev.Amount;
                hits.TryGetValue(ev.Source, out int h); hits[ev.Source] = h + 1;
                crits.TryGetValue(ev.Source, out int c); crits[ev.Source] = c + (ev.Crit ? 1 : 0);
            }
        }

        public (List<MeterRow>, double) Snapshot(double? nowOpt = null)
        {
            double now = nowOpt ?? Now();
            var raw = new List<MeterRow>();
            double elapsed;
            lock (sync)
            {
                if (!hasStart) return (raw, 0.0);
                if (now - last >= IdleReset)
                {
                    Clear();
                    return (raw, 0.0);
                }
                double end = now - last < IdleFreeze ? now : last;
                elapsed = Math.Max(end - start, 1.0);
                long grand = totals.Values.Sum();
                if (grand == 0) grand = 1;
                foreach (var kv in totals)
                {
                    raw.Add(new MeterRow
                    {
                        Key = kv.Key,
                        Total = kv.Value,
                        Dps = kv.Value / elapsed,
                        Pct = (double)kv.Value / grand,
                        CritRate = (double)crits[kv.Key] / Math.Max(hits[kv.Key], 1)
                    });
                }
            }
            raw.Sort((a, b) => b.Total.CompareTo(a.Total));
            foreach (var row in raw)                      // labels are looked up outside the meter's lock
            {
                row.Label = Labeler(row.Key);
                row.Cls = Classer(row.Key);
            }
            return (raw, elapsed);
        }
    }

    /// <summary>Decoded frames -> who damaged what. Thread-safe: capture thread writes, UI thread reads.</summary>
    public sealed class Combat
    {
        public static readonly Dictionary<string, string[]> DefaultOpcodes = new Dictionary<string, string[]>
        {
            { "hit",         new[] { "0438" } },   // direct damage (also carries some heals)
            { "tick",        new[] { "0538" } },   // damage / heal over time
            { "ident_self",  new[] { "3336" } },   // your own identity (name)
            { "ident_other", new[] { "4536" } },   // other players' identities
            { "spawn",       new[] { "4136" } },   // npc / summon spawn
            { "map_load",    new[] { "2136" } },
            { "heartbeat",   new[] { "0036" } },
        };

        // spawn kinds that are summons / spirits / effects (they have owners)
        static readonly HashSet<byte> SummonKinds = new HashSet<byte> { 0x1F, 0x5F, 0x1D, 0x5D };

        readonly object sync = new object();
        readonly Meter meter;
        readonly Status status;
        readonly string me;
        readonly Dictionary<ushort, string> ops = new Dictionary<ushort, string>();
        readonly Dictionary<int, string> players = new Dictionary<int, string>();
        readonly Dictionary<int, int> classes = new Dictionary<int, int>();
        readonly HashSet<int> npcs = new HashSet<int>();
        readonly Dictionary<int, int> summons = new Dictionary<int, int>();
        readonly HashSet<int> orphans = new HashSet<int>();
        readonly Dictionary<ushort, int> opCount = new Dictionary<ushort, int>();
        int? own;

        public Combat(Meter meter, Dictionary<string, string[]> overrides, Status status, string me)
        {
            this.meter = meter; this.status = status; this.me = me;
            var merged = new Dictionary<string, string[]>(DefaultOpcodes);
            if (overrides != null) foreach (var kv in overrides) merged[kv.Key] = kv.Value;
            foreach (var kv in merged)
                foreach (string hex in kv.Value)
                    ops[Convert.ToUInt16(hex, 16)] = kv.Key;
        }

        public static Dictionary<string, string[]> LoadOpcodes(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            return JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path));
        }

        // ---- naming helpers used by the UI thread
        public string Label(int key)
        {
            lock (sync)
            {
                if (key == -1) return "Summons (owner unknown)";
                if (players.TryGetValue(key, out string n) && !string.IsNullOrEmpty(n)) return n;
                return own == key ? "You" : "#" + key;
            }
        }

        public int ClassOf(int key)
        {
            lock (sync) { return classes.TryGetValue(key, out int c) ? c : 0; }
        }

        public bool IsMe(int key)
        {
            lock (sync)
            {
                if (own == key) return true;
                return !string.IsNullOrEmpty(me) && players.TryGetValue(key, out string n) && n == me;
            }
        }

        public string DumpStats()
        {
            lock (sync)
            {
                var top = opCount.OrderByDescending(kv => kv.Value).Take(14)
                                 .Select(kv => kv.Key.ToString("X4") + ":" + kv.Value);
                return "opcodes: " + string.Join(" ", top) + " | players: " + players.Count +
                       " | hits: " + status.Hits + " | bad: " + status.Bad;
            }
        }

        // ---- frame dispatch (capture thread)
        public void Dispatch(List<GameFrame> frames, double ts)
        {
            lock (sync)
            {
                foreach (var f in frames)
                {
                    opCount.TryGetValue(f.Op, out int n); opCount[f.Op] = n + 1;
                    if (!ops.TryGetValue(f.Op, out string name)) continue;
                    try
                    {
                        switch (name)
                        {
                            case "hit":
                            {
                                var h = Records.ParseHit(f.Body, out bool cast);
                                if (h != null) Credit(h.Target, h.Actor, h.Skill, h.Dmg, h.Crit, ts);
                                else if (!cast) status.Bad++;
                                break;
                            }
                            case "tick":
                            {
                                var t = Records.ParseTick(f.Body);
                                if (t != null) Credit(t.Target, t.Actor, t.Skill, t.Amount, false, ts);
                                break;
                            }
                            case "ident_self":
                            case "ident_other":
                            {
                                Records.ParseIdent(f.Body, out int pid, out string nm);
                                bool self = name == "ident_self";
                                if (self) own = pid;
                                if (nm != null) players[pid] = nm;
                                else if (self && !players.ContainsKey(pid)) players[pid] = "You";
                                break;
                            }
                            case "spawn":
                            {
                                var sp = Records.ParseSpawn(f.Body);
                                if (sp != null) Spawn(sp);
                                break;
                            }
                            case "map_load":
                                npcs.Clear(); summons.Clear(); orphans.Clear();
                                meter.MarkBoundary();
                                break;
                        }
                    }
                    catch (Exception)            // wire data must never kill the capture
                    {
                        status.Bad++;
                    }
                }
            }
        }

        void Spawn(SpawnInfo sp)
        {
            if (SummonKinds.Contains(sp.Kind))
            {
                if (sp.Owner.HasValue && sp.Owner.Value != sp.Id) summons[sp.Id] = sp.Owner.Value;
                else orphans.Add(sp.Id);
            }
            else if (!players.ContainsKey(sp.Id))
            {
                npcs.Add(sp.Id);
            }
        }

        int OwnerOf(int id)
        {
            for (int n = 0; n < 3; n++)
            {
                if (!summons.TryGetValue(id, out int o)) break;
                id = o;
            }
            return id;
        }

        void Credit(int target, int actor, uint skill, long dmg, bool crit, double ts)
        {
            if (dmg <= 1 || actor == target) return;                  // 1-dmg trap breaks, self-records
            if (players.ContainsKey(target) || npcs.Contains(actor)) return;   // heal / ally / mob hitting someone
            int src = orphans.Contains(actor) ? -1 : OwnerOf(actor);
            bool friendly = players.ContainsKey(src) || summons.ContainsKey(actor) || src == -1;
            if (!friendly && !npcs.Contains(target)) return;          // can't tell which side this is
            uint cls = skill / 1000000;
            if (src == actor && cls >= 11 && cls <= 19) classes[src] = (int)cls;
            status.Hits++;
            meter.Add(new DamageEvent { Ts = ts, Source = src, Skill = skill, Amount = dmg, Crit = crit });
        }
    }
}
