using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Aion2Meter
{
    /// <summary>Small helpers for little-endian reads and entity-id folding.</summary>
    public static class Wire
    {
        public static uint U32(byte[] b, int i) =>
            BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(b, i, 4));

        public static ulong U64(byte[] b, int i) =>
            BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(b, i, 8));

        /// <summary>Entity ids over 1,000,000 are folded into a small range.</summary>
        public static int Fold(ulong raw) =>
            raw <= 1000000UL ? (int)raw : (int)((raw & 0x3FFFUL) | 0x4000UL);
    }

    /// <summary>Sticky-failure reader: never throws on bad wire data, just sets Ok = false.</summary>
    public sealed class Reader
    {
        readonly byte[] b;
        public int I;
        public bool Ok = true;

        public Reader(byte[] data, int start = 0) { b = data; I = start; }

        public byte U8()
        {
            if (I >= b.Length) { Ok = false; return 0; }
            return b[I++];
        }

        public uint U32()
        {
            if (I + 4 > b.Length) { Ok = false; I = b.Length; return 0; }
            uint v = Wire.U32(b, I);
            I += 4;
            return v;
        }

        /// <summary>Little-endian base-128 varint.</summary>
        public ulong Varint()
        {
            ulong v = 0;
            int shift = 0;
            for (int n = 0; n < 10; n++)
            {
                if (I >= b.Length) { Ok = false; return 0; }
                byte c = b[I++];
                v |= (ulong)(c & 0x7F) << shift;
                if ((c & 0x80) == 0) return v;
                shift += 7;
            }
            Ok = false;
            return 0;
        }

        public void Skip(int n)
        {
            I += n;
            if (I > b.Length) { Ok = false; I = b.Length; }
        }

        /// <summary>Next byte without consuming it, or -1 at the end.</summary>
        public int Peek() => I < b.Length ? b[I] : -1;
    }

    public static class Lz4
    {
        public const int MaxOut = 4 << 20;

        /// <summary>Decode one LZ4 block. Returns null if the data is malformed.</summary>
        public static byte[] Decode(byte[] src, long rawSize)
        {
            int cap = (int)Math.Min(rawSize, (long)MaxOut);
            if (cap < 0) return null;
            var o = new byte[cap];
            int op = 0, i = 0, n = src.Length;
            try
            {
                while (i < n)
                {
                    int token = src[i++];
                    int lit = token >> 4;
                    if (lit == 15)
                    {
                        while (true)
                        {
                            int x = src[i++];
                            lit += x;
                            if (x != 255) break;
                        }
                    }
                    if (op + lit > cap || i + lit > n) return null;
                    Buffer.BlockCopy(src, i, o, op, lit);
                    op += lit;
                    i += lit;
                    if (i >= n) break;

                    int off = src[i] | (src[i + 1] << 8);
                    i += 2;
                    int ml = token & 15;
                    if (ml == 15)
                    {
                        while (true)
                        {
                            int x = src[i++];
                            ml += x;
                            if (x != 255) break;
                        }
                    }
                    ml += 4;
                    int s = op - off;
                    if (off == 0 || s < 0 || op + ml > cap) return null;
                    for (int k = 0; k < ml; k++)    // byte-wise: matches may overlap themselves
                        o[op++] = o[s + k];
                }
            }
            catch (IndexOutOfRangeException)
            {
                return null;
            }
            if (op == cap) return o;
            var r = new byte[op];
            Buffer.BlockCopy(o, 0, r, 0, op);
            return r;
        }
    }

    public readonly struct GameFrame
    {
        public readonly ushort Op;       // two opcode bytes, high byte first (e.g. 0x0438)
        public readonly byte[] Body;
        public readonly bool Flagged;    // had an F0..FE flag byte before the opcode

        public GameFrame(ushort op, byte[] body, bool flagged)
        {
            Op = op; Body = body; Flagged = flagged;
        }
    }

    public sealed class DesyncException : Exception { }

    /// <summary>
    /// Framing:  varint len, [flag F0..FE], opcode (2 bytes), body.
    /// Bytes on the wire = len + varint_bytes - 4.  Opcode FF FF = u32 raw_size + LZ4 block of more frames.
    /// </summary>
    public static class Framing
    {
        public const int MaxFrame = 1 << 20;
        static readonly byte[] HbPattern = { 0x0E, 0x00, 0x36 };

        /// <summary>Returns false if more bytes are needed. Throws on an impossible length.</summary>
        static bool ReadLen(byte[] buf, int len, int i, out long value, out int vb)
        {
            value = 0; vb = 0;
            long v = 0;
            int shift = 0;
            for (int k = 0; k < 5; k++)
            {
                if (i + k >= len) return false;
                byte c = buf[i + k];
                v |= (long)(c & 0x7F) << shift;
                if ((c & 0x80) == 0) { value = v; vb = k + 1; return true; }
                shift += 7;
            }
            throw new DesyncException();
        }

        /// <summary>Decode as many whole frames as buf holds. Returns the bytes consumed.</summary>
        public static int Decode(byte[] buf, int len, int depth, List<GameFrame> frames)
        {
            int pos = 0;
            while (pos < len)
            {
                if (buf[pos] == 0) { pos++; continue; }          // padding between frames
                if (!ReadLen(buf, len, pos, out long ln, out int vb)) break;
                long total = ln + vb - 4;
                if (total < vb + 2 || total > MaxFrame) throw new DesyncException();
                if (pos + total > len) break;

                int frStart = pos + vb;
                int frLen = (int)total - vb;
                int j = (buf[frStart] >= 0xF0 && buf[frStart] <= 0xFE) ? 1 : 0;
                if (frLen >= j + 2)
                {
                    ushort op = (ushort)((buf[frStart + j] << 8) | buf[frStart + j + 1]);
                    int bodyStart = frStart + j + 2;
                    int bodyLen = frLen - j - 2;
                    if (op == 0xFFFF)
                    {
                        if (depth < 2 && bodyLen >= 4)
                        {
                            uint rawSize = Wire.U32(buf, bodyStart);
                            var blk = new byte[bodyLen - 4];
                            Buffer.BlockCopy(buf, bodyStart + 4, blk, 0, blk.Length);
                            byte[] inner = Lz4.Decode(blk, rawSize);
                            if (inner != null)
                            {
                                var sub = new List<GameFrame>();
                                try
                                {
                                    Decode(inner, inner.Length, depth + 1, sub);
                                    frames.AddRange(sub);
                                }
                                catch (DesyncException) { }
                            }
                        }
                    }
                    else
                    {
                        var body = new byte[bodyLen];
                        Buffer.BlockCopy(buf, bodyStart, body, 0, bodyLen);
                        frames.Add(new GameFrame(op, body, j == 1));
                    }
                }
                pos += (int)total;
            }
            return pos;
        }

        /// <summary>Heartbeat = 0E 00 36 + u64 LE server unix-ms, which must be close to "now".</summary>
        public static int FindHeartbeat(byte[] buf, int len, double ts)
        {
            int start = 0;
            while (start < len)
            {
                int k = new ReadOnlySpan<byte>(buf, start, len - start).IndexOf(new ReadOnlySpan<byte>(HbPattern));
                if (k < 0) return -1;
                k += start;
                if (k + 11 > len) return -1;
                ulong ms = Wire.U64(buf, k + 3);
                if (Math.Abs(ms / 1000.0 - ts) < 86400) return k;
                start = k + 1;
            }
            return -1;
        }
    }

    // ----------------------------------------------------------------------
    // Record parsers. Layouts come from community write-ups of the Global client
    // (see README) and are NOT verified against a live client by me.
    // ----------------------------------------------------------------------
    public sealed class Hit
    {
        public int Target, Actor;
        public uint Skill;
        public long Dmg;
        public bool Crit;
    }

    public sealed class Tick
    {
        public int Target, Actor;
        public uint Skill;
        public long Amount;
    }

    public sealed class SpawnInfo
    {
        public int Id;
        public byte Kind;
        public int? Owner;
    }

    public static class Records
    {
        static int BlockSize(int layout)
        {
            switch (layout)
            {
                case 4: return 8;
                case 5: return 12;
                case 6: return 10;
                case 7: return 14;
                default: return -1;
            }
        }

        /// <summary>
        /// 04 38: target, switch, flag, actor (varints), skill u32, uid u8, dmg-type varint,
        /// layout block, optional 00 pad, scalar varint (~10,000), damage varint, ...
        /// Layout (switch &amp; 7) below 4 is a cast, not damage: returns null with cast = true.
        /// </summary>
        public static Hit ParseHit(byte[] body, out bool cast)
        {
            cast = false;
            var r = new Reader(body);
            ulong target = r.Varint();
            ulong sw = r.Varint();
            r.Varint();                               // flag
            ulong actor = r.Varint();
            uint skill = r.U32();
            r.U8();                                   // hit uid
            ulong dtype = r.Varint();
            int layout = (int)(sw & 7);
            if (!r.Ok) return null;
            if (layout < 4) { cast = true; return null; }
            int bs = BlockSize(layout);
            r.Skip(bs);
            if (!r.Ok) return null;

            int[] pads = layout != 4 ? new[] { 1, 0 } : new[] { 0, 1 };
            foreach (int pad in pads)
            {
                if (pad == 1 && r.Peek() != 0) continue;
                var rr = new Reader(body, r.I + pad);
                ulong scalar = rr.Varint();
                ulong dmg = rr.Varint();
                if (rr.Ok && scalar >= 1000 && scalar <= 100000 && dmg > 0 && dmg < 1000000000UL)
                {
                    return new Hit
                    {
                        Target = Wire.Fold(target),
                        Actor = Wire.Fold(actor),
                        Skill = skill,
                        Dmg = (long)dmg,
                        Crit = dtype == 3
                    };
                }
            }
            return null;
        }

        /// <summary>
        /// 05 38: target varint, effect u8, actor varint, varint, skill u32 (x100), amount.
        /// Effects 02 / 0A are damage; 01 / 09 / 0B / 30 are heals (ignored).
        /// </summary>
        public static Tick ParseTick(byte[] body)
        {
            var r = new Reader(body);
            ulong target = r.Varint();
            byte effect = r.U8();
            ulong actor = r.Varint();
            r.Varint();
            uint skill = r.U32();
            ulong amount = r.Varint();
            if (!r.Ok || (effect != 0x02 && effect != 0x0A) || amount == 0) return null;
            return new Tick
            {
                Target = Wire.Fold(target),
                Actor = Wire.Fold(actor),
                Skill = skill / 100,
                Amount = (long)amount
            };
        }

        public static bool ValidName(string s)
        {
            if (s.Length < 1 || s.Length > 16 || s.StartsWith("$")) return false;
            bool anyLetter = false;
            foreach (char c in s)
            {
                if (!char.IsLetterOrDigit(c)) return false;
                if (char.IsLetter(c)) anyLetter = true;
            }
            return anyLetter;
        }

        /// <summary>33 36 (you) / 45 36 (others): id varint, mask u32, flags u8, [name len u8, name].</summary>
        public static void ParseIdent(byte[] body, out int id, out string name)
        {
            name = null;
            var r = new Reader(body);
            id = Wire.Fold(r.Varint());
            r.U32();
            byte flags = r.U8();
            if (!r.Ok || (flags & 1) == 0) return;
            int ln = r.U8();
            if (!r.Ok || r.I + ln > body.Length) return;
            string s;
            try { s = new UTF8Encoding(false, true).GetString(body, r.I, ln); }
            catch (DecoderFallbackException) { return; }
            if (ValidName(s)) name = s;
        }

        /// <summary>41 36: id varint, 3-byte mask (first byte = kind) ... owner u32 after 07 02 06.</summary>
        public static SpawnInfo ParseSpawn(byte[] body)
        {
            var r = new Reader(body);
            int sid = Wire.Fold(r.Varint());
            if (!r.Ok || r.I + 3 > body.Length) return null;
            var info = new SpawnInfo { Id = sid, Kind = body[r.I] };
            for (int k = 0; k + 7 <= body.Length; k++)
            {
                if (body[k] == 0x07 && body[k + 1] == 0x02 && body[k + 2] == 0x06)
                {
                    info.Owner = Wire.Fold(Wire.U32(body, k + 3));
                    break;
                }
            }
            return info;
        }
    }
}
