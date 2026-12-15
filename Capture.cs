using System;
using System.Collections.Generic;
using SharpPcap;
using SharpPcap.LibPcap;

namespace Aion2Meter
{
    // ----------------------------------------------------------------------
    // Raw packet -> TCP segment (Ethernet / loopback / raw IP, IPv4 + IPv6)
    // ----------------------------------------------------------------------
    public struct TcpInfo
    {
        public ushort SrcPort, DstPort;
        public uint Seq;
        public byte Flags;
        public ulong AddrKey;
        public byte[] Payload;
    }

    public static class PacketParser
    {
        static uint BE32(byte[] d, int i) =>
            ((uint)d[i] << 24) | ((uint)d[i + 1] << 16) | ((uint)d[i + 2] << 8) | d[i + 3];

        /// <param name="link">pcap link type: 0 = loopback (BSD null), 1 = Ethernet, 101 = raw IP, 113 = Linux cooked</param>
        public static bool TryParseTcp(byte[] d, int link, out TcpInfo t)
        {
            t = default(TcpInfo);
            int ip;
            switch (link)
            {
                case 1:
                {
                    if (d.Length < 14) return false;
                    ip = 14;
                    int et = (d[12] << 8) | d[13];
                    while ((et == 0x8100 || et == 0x88A8) && d.Length >= ip + 4)   // VLAN tags
                    {
                        et = (d[ip + 2] << 8) | d[ip + 3];
                        ip += 4;
                    }
                    if (et != 0x0800 && et != 0x86DD) return false;
                    break;
                }
                case 0: ip = 4; break;
                case 101: ip = 0; break;
                case 113: ip = 16; break;
                default: return false;
            }
            if (d.Length < ip + 20) return false;

            int ver = d[ip] >> 4;
            int tcpOff, end;
            ulong addr;
            if (ver == 4)
            {
                int ihl = (d[ip] & 15) * 4;
                if (ihl < 20 || d.Length < ip + ihl + 20 || d[ip + 9] != 6) return false;
                int total = (d[ip + 2] << 8) | d[ip + 3];
                end = total == 0 ? d.Length : Math.Min(d.Length, ip + total);   // strips Ethernet padding
                tcpOff = ip + ihl;
                addr = ((ulong)BE32(d, ip + 12) << 32) | BE32(d, ip + 16);
            }
            else if (ver == 6)
            {
                if (d.Length < ip + 60 || d[ip + 6] != 6) return false;
                int pl = (d[ip + 4] << 8) | d[ip + 5];
                end = pl == 0 ? d.Length : Math.Min(d.Length, ip + 40 + pl);
                tcpOff = ip + 40;
                ulong h = 1469598103934665603UL;
                for (int k = ip + 8; k < ip + 40; k++) { h ^= d[k]; h *= 1099511628211UL; }
                addr = h;
            }
            else return false;

            if (end < tcpOff + 20) return false;
            int dataOff = (d[tcpOff + 12] >> 4) * 4;
            if (dataOff < 20 || tcpOff + dataOff > end) return false;

            int n = end - tcpOff - dataOff;
            var payload = new byte[n];
            Buffer.BlockCopy(d, tcpOff + dataOff, payload, 0, n);
            t = new TcpInfo
            {
                SrcPort = (ushort)((d[tcpOff] << 8) | d[tcpOff + 1]),
                DstPort = (ushort)((d[tcpOff + 2] << 8) | d[tcpOff + 3]),
                Seq = BE32(d, tcpOff + 4),
                Flags = d[tcpOff + 13],
                AddrKey = addr,
                Payload = payload
            };
            return true;
        }
    }

    // ----------------------------------------------------------------------
    // TCP reassembly + per-flow state
    // ----------------------------------------------------------------------
    public sealed class ByteBuf
    {
        public byte[] Data = new byte[8192];
        public int Len;

        public void Append(byte[] src)
        {
            if (Len + src.Length > Data.Length)
                Array.Resize(ref Data, Math.Max(Data.Length * 2, Len + src.Length));
            Buffer.BlockCopy(src, 0, Data, Len, src.Length);
            Len += src.Length;
        }

        public void RemoveFront(int n)
        {
            if (n <= 0) return;
            if (n >= Len) { Len = 0; return; }
            Buffer.BlockCopy(Data, n, Data, 0, Len - n);
            Len -= n;
        }

        public void Clear() { Len = 0; }
    }

    /// <summary>Puts TCP segments back in order (handles reordering, retransmits, sequence wraparound, lost packets).</summary>
    public sealed class Reassembler
    {
        const double HoleWait = 0.3;             // seconds a hole may wait before it is called a gap
        const uint Half = 0x80000000;
        readonly Dictionary<uint, byte[]> pending = new Dictionary<uint, byte[]>();
        bool started;
        uint next;
        double holeSince = double.NaN;

        public void Reset(uint seq)
        {
            next = seq; started = true;
            pending.Clear();
            holeSince = double.NaN;
        }

        static byte[] Tail(byte[] d, int from)
        {
            var r = new byte[d.Length - from];
            Buffer.BlockCopy(d, from, r, 0, r.Length);
            return r;
        }

        void Insert(uint seq, byte[] data)
        {
            uint rel = unchecked(seq - next);
            if (rel >= Half)                                  // starts before what we already have
            {
                uint behind = unchecked(next - seq);
                if (behind >= (uint)data.Length) return;
                data = Tail(data, (int)behind);
                seq = next;
                rel = 0;
            }
            if (rel > (4u << 20)) return;                     // stray segment far ahead
            if (!pending.TryGetValue(seq, out byte[] old) || data.Length > old.Length)
                pending[seq] = data;
        }

        void Drain(List<byte[]> output)
        {
            bool progress = true;
            while (progress && pending.Count > 0)
            {
                progress = false;
                foreach (uint s in new List<uint>(pending.Keys))
                {
                    uint rel = unchecked(s - next);
                    if (rel == 0 || rel >= Half)
                    {
                        byte[] d = pending[s];
                        pending.Remove(s);
                        progress = true;
                        if (rel >= Half)
                        {
                            uint behind = unchecked(next - s);
                            if (behind >= (uint)d.Length) continue;
                            d = Tail(d, (int)behind);
                        }
                        output.Add(d);
                        next = unchecked(next + (uint)d.Length);
                    }
                }
            }
        }

        long PendingBytes()
        {
            long n = 0;
            foreach (var v in pending.Values) n += v.Length;
            return n;
        }

        /// <summary>Returns in-order chunks. gap = true if a hole was given up on.</summary>
        public List<byte[]> Add(uint seq, byte[] data, double now, out bool gap)
        {
            var output = new List<byte[]>();
            gap = false;
            if (data.Length == 0) return output;
            if (!started) { next = seq; started = true; }
            Insert(seq, data);
            Drain(output);
            if (pending.Count > 0)
            {
                if (double.IsNaN(holeSince)) holeSince = now;
                else if (now - holeSince > HoleWait || PendingBytes() > (1 << 20))
                {
                    uint best = 0, bestRel = uint.MaxValue;
                    foreach (uint s in pending.Keys)
                    {
                        uint rel = unchecked(s - next);
                        if (rel < bestRel) { bestRel = rel; best = s; }
                    }
                    next = best;
                    holeSince = double.NaN;
                    gap = true;
                    Drain(output);
                }
            }
            else holeSince = double.NaN;
            return output;
        }
    }

    /// <summary>One TCP direction of one connection.</summary>
    public sealed class Flow
    {
        readonly Reassembler re = new Reassembler();
        readonly ByteBuf buf = new ByteBuf();
        double lastHb;
        int hbCount;
        long seen;
        public bool Synced, Confirmed, Dead;

        /// <param name="relay">true when we don't know which flow is the game (VPN / ping reducer): a flow must prove itself with heartbeats</param>
        public Flow(bool relay) { Confirmed = !relay; }

        public void OnPacket(uint seq, bool syn, byte[] payload, double ts, Action<List<GameFrame>, double> dispatch)
        {
            if (Dead) return;
            if (syn)                                           // fresh stream: frames start aligned
            {
                re.Reset(unchecked(seq + 1));
                buf.Clear();
                Synced = true;
                lastHb = ts;
            }
            var chunks = re.Add(seq, payload, ts, out bool gap);
            if (gap) { Synced = false; buf.Clear(); }
            foreach (var c in chunks)
            {
                seen += c.Length;
                buf.Append(c);
                Decode(ts, dispatch);
            }
            if (!Confirmed && seen > (256 << 10)) Dead = true; // lots of data, no heartbeats: not the game
        }

        void Decode(double ts, Action<List<GameFrame>, double> dispatch)
        {
            if (Synced && ts - lastHb > 3.0) Synced = false;   // heartbeats stopped: we are misaligned
            var frames = new List<GameFrame>();
            while (true)
            {
                if (!Synced)
                {
                    int k = Framing.FindHeartbeat(buf.Data, buf.Len, ts);
                    if (k < 0)
                    {
                        buf.RemoveFront(Math.Max(0, buf.Len - 11));
                        return;
                    }
                    buf.RemoveFront(k);
                    Synced = true;
                    lastHb = ts;
                }
                frames.Clear();
                try
                {
                    int used = Framing.Decode(buf.Data, buf.Len, 0, frames);
                    buf.RemoveFront(used);
                    break;
                }
                catch (DesyncException)
                {
                    Synced = false;
                    buf.RemoveFront(1);
                }
            }
            foreach (var f in frames)
            {
                if (f.Op == 0x0036 && !f.Flagged && f.Body.Length == 8)
                {
                    lastHb = ts;
                    if (++hbCount >= 3) Confirmed = true;
                }
            }
            if (Confirmed && frames.Count > 0) dispatch(frames, ts);
        }
    }

    /// <summary>All TCP flows seen; routes server-to-client packets to the right Flow.</summary>
    public sealed class FlowTable
    {
        readonly Combat combat;
        readonly int port;
        readonly bool relay;
        readonly Status status;
        readonly object sync = new object();
        readonly Dictionary<(ulong, ulong), Flow> flows = new Dictionary<(ulong, ulong), Flow>();

        public FlowTable(Combat combat, int port, bool relay, Status status)
        {
            this.combat = combat; this.port = port; this.relay = relay; this.status = status;
        }

        public void Packet(byte[] data, int link, double ts)
        {
            if (!PacketParser.TryParseTcp(data, link, out TcpInfo t)) return;
            if (!relay && t.SrcPort != port) return;           // server -> client only
            bool syn = (t.Flags & 0x02) != 0;
            if (t.Payload.Length == 0 && !syn) return;

            lock (sync)                                        // several adapters can call in at once
            {
                var key = (t.AddrKey, ((ulong)t.SrcPort << 16) | t.DstPort);
                if (!flows.TryGetValue(key, out Flow flow))
                {
                    if (flows.Count > 256) flows.Clear();
                    flow = new Flow(relay);
                    flows[key] = flow;
                }
                flow.OnPacket(t.Seq, syn, t.Payload, ts, combat.Dispatch);
                if ((t.Flags & 0x05) != 0) flows.Remove(key);  // FIN / RST

                int live = 0;
                bool synced = false;
                foreach (var f in flows.Values)
                {
                    if (f.Confirmed && !f.Dead) { live++; if (f.Synced) synced = true; }
                }
                status.Flows = live;
                status.Synced = synced;
            }
        }
    }

    // ----------------------------------------------------------------------
    // Npcap capture through SharpPcap (read-only: nothing is ever sent)
    // ----------------------------------------------------------------------
    public sealed class CaptureService
    {
        readonly FlowTable table;
        readonly Status status;
        readonly List<string> ifaceFilters;
        readonly string bpf;
        readonly List<ICaptureDevice> devices = new List<ICaptureDevice>();
        bool live = true;

        public CaptureService(FlowTable table, Status status, List<string> ifaceFilters, string bpf)
        {
            this.table = table; this.status = status; this.ifaceFilters = ifaceFilters; this.bpf = bpf;
        }

        static bool Matches(ICaptureDevice dev, List<string> filters)
        {
            if (filters.Count == 0) return true;
            string text = (dev.Name + " " + dev.Description).ToLowerInvariant();
            foreach (var f in filters)
                if (text.Contains(f.ToLowerInvariant())) return true;
            return false;
        }

        public static string ListAdapters()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var dev in CaptureDeviceList.Instance)
                sb.AppendLine(dev.Description + "\n    " + dev.Name);
            return sb.Length == 0 ? "No adapters found (is Npcap installed?)" : sb.ToString();
        }

        /// <summary>Opens every matching adapter (not promiscuous) and starts capturing in the background.</summary>
        public void StartLive()
        {
            string lastError = "";
            try
            {
                foreach (var dev in CaptureDeviceList.Instance)
                {
                    if (!Matches(dev, ifaceFilters)) continue;
                    try
                    {
                        dev.Open(DeviceModes.None, 1000);
                        dev.Filter = bpf;
                        dev.OnPacketArrival += OnPacket;
                        dev.StartCapture();
                        devices.Add(dev);
                    }
                    catch (Exception ex) { lastError = ex.Message; }   // virtual adapters often can't be opened
                }
            }
            catch (Exception ex)
            {
                status.Error = Trim("Npcap problem: " + ex.Message);
                return;
            }
            if (devices.Count == 0)
                status.Error = Trim("no adapter could be opened " + lastError + " (admin / Npcap?)");
        }

        /// <summary>Replay a .pcap / .pcapng file (blocks until finished).</summary>
        public void Replay(string path)
        {
            live = false;
            try
            {
                var dev = new CaptureFileReaderDevice(path);
                dev.Open();
                dev.OnPacketArrival += OnPacket;
                devices.Add(dev);
                dev.Capture();
                status.Note = "replay finished";
            }
            catch (Exception ex)
            {
                status.Error = Trim("replay failed: " + ex.Message);
            }
        }

        void OnPacket(object sender, PacketCapture e)
        {
            try
            {
                var raw = e.GetPacket();
                double ts = live
                    ? Meter.Now()
                    : new DateTimeOffset(DateTime.SpecifyKind(raw.Timeval.Date, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / 1000.0;
                table.Packet(raw.Data, (int)raw.LinkLayerType, ts);
            }
            catch (Exception)
            {
                status.Bad++;
            }
        }

        public void Stop()
        {
            foreach (var d in devices)
            {
                try { d.StopCapture(); } catch (Exception) { }
                try { d.Close(); } catch (Exception) { }
            }
            devices.Clear();
        }

        static string Trim(string s)
        {
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length > 58 ? s.Substring(0, 58) : s;
        }
    }
}
