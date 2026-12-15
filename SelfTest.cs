using System;
using System.Collections.Generic;
using System.Text;

namespace Aion2Meter
{
    /// <summary>
    /// Built-in checks of the decoder (framing, LZ4, hit parsing, TCP reassembly, end-to-end DPS).
    /// Run with:  Aion2Meter.exe --selftest   (the result appears in a message box).
    /// </summary>
    public static class SelfTest
    {
        static int pass, fail;
        static StringBuilder log;

        static void Check(bool ok, string name)
        {
            if (ok) pass++;
            else { fail++; log.AppendLine("FAIL: " + name); }
        }

        public static (string, int) Run()
        {
            pass = 0; fail = 0; log = new StringBuilder();
            try { Tests(); }
            catch (Exception ex) { fail++; log.AppendLine("EXCEPTION: " + ex); }
            string head = fail == 0 ? "ALL " + pass + " CHECKS PASSED" : fail + " FAILED, " + pass + " passed";
            return (head + "\n\n" + log, fail);
        }

        // ---- builders for fake wire data -------------------------------------------------
        static byte[] Vi(ulong n)
        {
            var l = new List<byte>();
            while (true)
            {
                byte b = (byte)(n & 0x7F);
                n >>= 7;
                if (n != 0) l.Add((byte)(b | 0x80));
                else { l.Add(b); return l.ToArray(); }
            }
        }

        static byte[] Cat(params byte[][] parts)
        {
            var l = new List<byte>();
            foreach (var p in parts) l.AddRange(p);
            return l.ToArray();
        }

        static byte[] Fr(ushort op, byte[] body)
        {
            var inner = Cat(new byte[] { (byte)(op >> 8), (byte)(op & 0xFF) }, body);
            return Cat(Vi((ulong)inner.Length + 4), inner);
        }

        static byte[] Hb(double t) => Fr(0x0036, BitConverter.GetBytes((ulong)(t * 1000)));

        static byte[] HitBody(ulong target, ulong sw, ulong actor, uint skill, ulong dmg,
                              ulong scalar = 12660, ulong dtype = 2, bool pad = true)
        {
            int blk;
            switch (sw & 7) { case 5: blk = 12; break; case 6: blk = 10; break; case 7: blk = 14; break; default: blk = 8; break; }
            return Cat(Vi(target), Vi(sw), Vi(0), Vi(actor), BitConverter.GetBytes(skill), new byte[] { 1 }, Vi(dtype),
                       new byte[blk], pad ? new byte[] { 0 } : new byte[0], Vi(scalar), Vi(dmg),
                       new byte[] { 0x01, 0xC3, 0x41, 0x4A, 0x07, 0x02, 0x00 });
        }

        static byte[] Ident(ushort op, ulong pid, string name)
        {
            var nm = Encoding.UTF8.GetBytes(name);
            return Fr(op, Cat(Vi(pid), new byte[4], new byte[] { 0x07, (byte)nm.Length }, nm, new byte[] { 0x01, 0x00 }));
        }

        static byte[] Spawn(ulong sid, byte kind, ulong? owner = null)
        {
            var b = Cat(Vi(sid), new byte[] { kind, 0x20, 0x00 }, new byte[6]);
            if (owner.HasValue)
                b = Cat(b, new byte[] { 0x07, 0x02, 0x06 }, BitConverter.GetBytes((uint)owner.Value));
            return Fr(0x4136, b);
        }

        static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
        static bool Eq(byte[] a, byte[] b) => a != null && a.AsSpan().SequenceEqual(b);
        static string Join(List<byte[]> parts) => Encoding.ASCII.GetString(Cat(parts.ToArray()));

        // ---- the checks ------------------------------------------------------------------
        static void Tests()
        {
            double now = Meter.Now();

            // 1. a real 05 38 frame copied from a public A2Tools bug report
            var real = Convert.FromHexString("1B0538F3B7020EA17B020854D6514D01C3414A07D780D100");
            var fr = new List<GameFrame>();
            int used = Framing.Decode(real, real.Length, 0, fr);
            Check(used == 24 && fr.Count == 1 && fr[0].Op == 0x0538 && fr[0].Body.Length == 21,
                  "real 05 38 frame from a public bug report");

            // 2. heartbeat
            var hb = Hb(now);
            fr = new List<GameFrame>();
            used = Framing.Decode(hb, hb.Length, 0, fr);
            Check(used == 11 && fr.Count == 1 && fr[0].Op == 0x0036 && fr[0].Body.Length == 8, "heartbeat frame");
            var junk = Cat(new byte[] { 1, 2 }, hb);
            Check(Framing.FindHeartbeat(junk, junk.Length, now) == 2, "find heartbeat in a byte stream");

            // 3. LZ4
            Check(Eq(Lz4.Decode(Convert.FromHexString("40616263640400"), 8), Ascii("abcdabcd")), "lz4 literal + match");
            Check(Eq(Lz4.Decode(Convert.FromHexString("13610100"), 8), Ascii("aaaaaaaa")), "lz4 overlapping match");
            Check(Lz4.Decode(Convert.FromHexString("4061"), 8) == null, "lz4 truncated input is rejected");

            // 4. hit records (04 38)
            var issue = Cat(Convert.FromHexString("F3B702"), new byte[] { 0x46, 0x00 }, Convert.FromHexString("A17B"),
                            BitConverter.GetBytes(13110120u), new byte[] { 0x01, 0x02 }, new byte[10], new byte[] { 0x00 },
                            Convert.FromHexString("F462C504"), Convert.FromHexString("01C3414A070200"));
            var h = Records.ParseHit(issue, out bool cast);
            Check(h != null && h.Dmg == 581 && h.Skill == 13110120 && !h.Crit && !cast,
                  "hit with absorb block (layout 6) reads 581");
            h = Records.ParseHit(HitBody(5, 0x04, 6, 12345678, 900, 10000, 2, false), out cast);
            Check(h != null && h.Dmg == 900, "layout 4 hit (no pad)");
            h = Records.ParseHit(HitBody(5, 0x46, 6, 12345678, 1234, 12660, 3), out cast);
            Check(h != null && h.Dmg == 1234 && h.Crit, "crit flag");
            h = Records.ParseHit(HitBody(5, 0x00, 6, 12345678, 900), out cast);
            Check(h == null && cast, "cast records are skipped without counting as errors");

            // 5. TCP reassembly: out of order, retransmit, sequence wraparound, gap
            var r = new Reassembler();
            r.Reset(0xFFFFFFF0u);
            var o1 = r.Add(0xFFFFFFF8u, Ascii("BBBBBBBB"), 0.0, out bool g1);
            var o2 = r.Add(0xFFFFFFF0u, Ascii("AAAAAAAA"), 0.01, out bool g2);
            var o3 = r.Add(0xFFFFFFF0u, Ascii("AAAAAAAA"), 0.02, out bool g3);
            Check(o1.Count == 0 && !g1 && Join(o2) == "AAAAAAAABBBBBBBB" && o3.Count == 0 && !g3,
                  "reassembly across sequence wraparound + retransmit");
            var r2 = new Reassembler();
            r2.Reset(100);
            r2.Add(110, Ascii("later"), 0.0, out _);
            var o4 = r2.Add(120, Ascii("x"), 0.5, out bool g4);
            Check(g4 && Join(o4) == "later", "gap is given up on after 0.3 s");

            // 6. DPS maths
            var m2 = new Meter();
            double t = now;
            for (int i = 0; i < 10; i++)
            {
                m2.Add(new DamageEvent { Ts = t + i * 0.5, Source = 1, Amount = 1000 });
                m2.Add(new DamageEvent { Ts = t + i * 0.5, Source = 2, Amount = 500 });
            }
            var (r5, el) = m2.Snapshot(t + 5);
            Check(r5.Count == 2 && r5[0].Total == 10000 && Math.Abs(r5[0].Dps - 2000) < 1 && Math.Abs(el - 5.0) < 0.01,
                  "DPS = total / fight time");
            var (rIdle, idleElapsed) = m2.Snapshot(t + 9.5);
            Check(rIdle.Count == 0 && idleElapsed == 0, "meter clears after 5 seconds without hits");
            m2.Add(new DamageEvent { Ts = t + 60, Source = 1, Amount = 100 });
            var (r6, _) = m2.Snapshot(t + 60.5);
            Check(r6.Count == 1 && r6[0].Total == 100, "idle gap starts a new fight");

            // 7. end to end: identities, spawns, direct hits, a summon, a heal; delivered in odd-sized chunks
            double t0 = Meter.Now();
            var stream = new List<byte>();
            stream.AddRange(Hb(t0));
            stream.AddRange(Ident(0x3336, 100, "Kaelen"));
            stream.AddRange(Ident(0x4536, 101, "Mirael"));
            stream.AddRange(Spawn(500, 0x14));              // an enemy
            stream.AddRange(Spawn(600, 0x1F, 101));         // a summon owned by Mirael
            for (int i = 0; i < 20; i++)
            {
                stream.AddRange(Hb(t0 + i * 0.05));
                stream.AddRange(Fr(0x0438, HitBody(500, 0x46, 100, 13110120, (ulong)(1000 + i), 12660, i % 4 == 0 ? 3UL : 2UL)));
                stream.AddRange(Fr(0x0438, HitBody(500, 0x46, 600, 16990001, 400)));    // summon hit -> Mirael
                stream.AddRange(Fr(0x0438, HitBody(101, 0x46, 100, 17000000, 5000)));   // heal on an ally -> ignored
            }
            var meter = new Meter();
            var status = new Status();
            var combat = new Combat(meter, null, status, "Kaelen");
            meter.Labeler = combat.Label;
            meter.Classer = combat.ClassOf;
            var flow = new Flow(false);
            var data = stream.ToArray();
            uint seq = 5000;
            for (int i = 0; i < data.Length; i += 37)
            {
                int n = Math.Min(37, data.Length - i);
                var chunk = new byte[n];
                Buffer.BlockCopy(data, i, chunk, 0, n);
                flow.OnPacket(seq, false, chunk, t0 + 1, combat.Dispatch);
                seq += (uint)n;
            }
            var (rows, _) = meter.Snapshot(t0 + 1);
            Check(rows.Count == 2 && rows[0].Label == "Kaelen" && rows[1].Label == "Mirael", "party is ranked by name");
            Check(rows.Count == 2 && rows[0].Total == 20190 && rows[1].Total == 8000,
                  "totals: summon credited to its owner, heal ignored");
            Check(rows.Count == 2 && rows[0].Cls == 13, "class read from skill code (13 = Assassin)");
            Check(combat.IsMe(100), "own character recognised");
            Check(status.Bad == 0, "no parse errors");

            // 8. an LZ4 bundle containing a frame
            var inner = Fr(0x0438, HitBody(500, 0x46, 100, 13110120, 777));
            int lit = inner.Length;
            var blk = new List<byte> { (byte)(lit >= 15 ? 15 << 4 : lit << 4) };
            if (lit >= 15) blk.Add((byte)(lit - 15));
            blk.AddRange(inner);
            var bundle = Fr(0xFFFF, Cat(BitConverter.GetBytes((uint)inner.Length), blk.ToArray()));
            fr = new List<GameFrame>();
            Framing.Decode(bundle, bundle.Length, 0, fr);
            Check(fr.Count == 1 && fr[0].Op == 0x0438, "frame inside an LZ4 bundle");
        }
    }
}
