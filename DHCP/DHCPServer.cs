// DHCPServer.cs  (C# 5)  -  tek dosya: paket + Host/StaticHost + DHCP sunucusu
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

// Sabit boyutlu (36 bayt), acik alanli DHCP paketi
class DhcpPacket
{
    public const int Size = 36;
    public const byte BootRequest = 1, BootReply = 2;
    public const byte Discover = 1, Offer = 2, Request = 3, Ack = 5, Nak = 6, Release = 7;

    public byte Op;                   // [0]      1=istemci->sunucu, 2=sunucu->istemci
    public byte MessageType;          // [1]      DISCOVER/OFFER/REQUEST/ACK/NAK/RELEASE
    public uint Xid;                  // [2..5]   islem kimligi
    public uint Ciaddr;               // [6..9]   istenen / mevcut IP (REQUEST, RELEASE)
    public uint Yiaddr;               // [10..13] sunucunun verdigi IP
    public uint Siaddr;               // [14..17] sunucu IP
    public byte[] Chaddr = new byte[6]; // [18..23] istemci MAC
    public uint Mask;                 // [24..27]
    public uint Gateway;              // [28..31]
    public uint LeaseSeconds;         // [32..35]

    public byte[] ToBytes()
    {
        byte[] b = new byte[Size];
        b[0] = Op;
        b[1] = MessageType;
        PutUInt(b, 2, Xid);
        PutUInt(b, 6, Ciaddr);
        PutUInt(b, 10, Yiaddr);
        PutUInt(b, 14, Siaddr);
        Buffer.BlockCopy(Chaddr, 0, b, 18, 6);
        PutUInt(b, 24, Mask);
        PutUInt(b, 28, Gateway);
        PutUInt(b, 32, LeaseSeconds);
        return b;
    }

    public static DhcpPacket FromBytes(byte[] b)
    {
        if (b == null || b.Length < Size) return null;
        DhcpPacket p = new DhcpPacket();
        p.Op = b[0];
        p.MessageType = b[1];
        p.Xid = GetUInt(b, 2);
        p.Ciaddr = GetUInt(b, 6);
        p.Yiaddr = GetUInt(b, 10);
        p.Siaddr = GetUInt(b, 14);
        Buffer.BlockCopy(b, 18, p.Chaddr, 0, 6);
        p.Mask = GetUInt(b, 24);
        p.Gateway = GetUInt(b, 28);
        p.LeaseSeconds = GetUInt(b, 32);
        return p;
    }

    static void PutUInt(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    static uint GetUInt(byte[] b, int o)
    {
        return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
    }

    public static uint IpToUInt(string ip) { return GetUInt(IPAddress.Parse(ip).GetAddressBytes(), 0); }

    public static string UIntToIp(uint v)
    {
        return string.Format("{0}.{1}.{2}.{3}", v >> 24, (v >> 16) & 255, (v >> 8) & 255, v & 255);
    }

    public static string MacToString(byte[] m) { return BitConverter.ToString(m).Replace('-', ':'); }

    public static string TypeName(byte t)
    {
        switch (t)
        {
            case Discover: return "DISCOVER";
            case Offer: return "OFFER";
            case Request: return "REQUEST";
            case Ack: return "ACK";
            case Nak: return "NAK";
            case Release: return "RELEASE";
            default: return "?" + t;
        }
    }
}

// Ortak komut dongusu: show ip, echo <msg>, exit, quit
class Host
{
    public string Ip = "0.0.0.0";
    public string Mac = "00:00:00:00:00:00";

    public void Run()
    {
        while (true)
        {
            Console.Write("> ");
            string line = Console.ReadLine();
            if (line == null) break;
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line == "exit" || line == "quit") break;
            if (line == "show ip") ShowIp();
            else if (line == "echo" || line.StartsWith("echo ")) Console.WriteLine(line.Length > 5 ? line.Substring(5) : "");
            else if (!HandleCommand(line)) Console.WriteLine("Bilinmeyen komut: " + line);
        }
        OnExit();
    }

    protected virtual void ShowIp() { Console.WriteLine("IP: " + Ip + "  MAC: " + Mac); }
    protected virtual bool HandleCommand(string line) { return false; }
    protected virtual void OnExit() { }
}

class StaticHost : Host
{
    public StaticHost(string ip, string mac) { Ip = ip; Mac = mac; }
}

class DHCPServer : StaticHost
{
    class Lease { public uint Ip; public DateTime ExpiresUtc; }

    int port = 6767;
    uint poolStart, poolEnd, mask, gateway;
    int leaseSeconds = 60;
    Dictionary<string, Lease> leases = new Dictionary<string, Lease>(); // MAC -> kiralama
    Dictionary<string, uint> offers = new Dictionary<string, uint>();   // MAC -> teklif edilen IP
    object sync = new object();
    UdpClient udp;
    volatile bool running = true;

    DHCPServer(string ip) : base(ip, "02:00:00:00:00:02") { }

    static void Main(string[] args)
    {
        string confPath = args.Length > 1 ? args[1] : "DHCPServer.conf";
        Dictionary<string, string> conf = ReadConf(confPath);

        DHCPServer s = new DHCPServer(args.Length > 0 ? args[0] : Get(conf, "server_ip", "127.0.0.2"));
        s.port = int.Parse(Get(conf, "port", "6767"));
        s.poolStart = DhcpPacket.IpToUInt(Get(conf, "pool_start", "127.0.0.100"));
        s.poolEnd = DhcpPacket.IpToUInt(Get(conf, "pool_end", "127.0.0.150"));
        s.leaseSeconds = int.Parse(Get(conf, "lease_seconds", "60"));
        s.mask = DhcpPacket.IpToUInt(Get(conf, "subnet_mask", "255.0.0.0"));
        s.gateway = DhcpPacket.IpToUInt(Get(conf, "gateway", "127.0.0.1"));

        try { s.udp = new UdpClient(new IPEndPoint(IPAddress.Parse(s.Ip), s.port)); }
        catch (SocketException e) { Console.WriteLine("Port acilamadi: " + e.Message); return; }

        Console.WriteLine(string.Format("DHCP sunucusu {0}:{1}  havuz {2}-{3}  lease {4} sn",
            s.Ip, s.port, DhcpPacket.UIntToIp(s.poolStart), DhcpPacket.UIntToIp(s.poolEnd), s.leaseSeconds));
        Thread t = new Thread(s.Listen);
        t.IsBackground = true;
        t.Start();
        s.Run();
    }

    static Dictionary<string, string> ReadConf(string path)
    {
        Dictionary<string, string> d = new Dictionary<string, string>();
        if (!File.Exists(path)) { Console.WriteLine(path + " yok, varsayilanlar kullaniliyor."); return d; }
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            int eq = line.IndexOf('=');
            if (eq > 0) d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
        }
        return d;
    }

    static string Get(Dictionary<string, string> d, string key, string def)
    {
        string v;
        return d.TryGetValue(key, out v) ? v : def;
    }

    void Listen()
    {
        while (running)
        {
            IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
            byte[] data;
            try { data = udp.Receive(ref from); }
            catch (SocketException) { continue; }          // Windows: ICMP port unreachable (10054)
            catch (ObjectDisposedException) { return; }

            DhcpPacket p = DhcpPacket.FromBytes(data);
            if (p == null || p.Op != DhcpPacket.BootRequest) continue;
            DhcpPacket reply = Handle(p);
            if (reply == null) continue;
            byte[] b = reply.ToBytes();
            try { udp.Send(b, b.Length, from); } catch (SocketException) { }   // loopback: unicast cevap
        }
    }

    DhcpPacket Handle(DhcpPacket p)
    {
        string mac = DhcpPacket.MacToString(p.Chaddr);
        lock (sync)
        {
            RemoveExpired();
            if (p.MessageType == DhcpPacket.Discover)
            {
                Log("DISCOVER xid=" + p.Xid.ToString("X8") + " mac=" + mac);
                uint ip = FindFreeIp(mac);
                if (ip == 0) { Log("Havuz dolu, OFFER yok."); return null; }
                offers[mac] = ip;
                Log("OFFER    xid=" + p.Xid.ToString("X8") + " -> " + DhcpPacket.UIntToIp(ip));
                return MakeReply(p, DhcpPacket.Offer, ip);
            }
            if (p.MessageType == DhcpPacket.Request)
            {
                Log("REQUEST  xid=" + p.Xid.ToString("X8") + " mac=" + mac + " ip=" + DhcpPacket.UIntToIp(p.Ciaddr));
                uint offered;
                Lease l;
                bool ok = (offers.TryGetValue(mac, out offered) && offered == p.Ciaddr)
                       || (leases.TryGetValue(mac, out l) && l.Ip == p.Ciaddr);   // yeni kiralama veya renew
                if (!ok)
                {
                    Log("NAK      xid=" + p.Xid.ToString("X8"));
                    return MakeReply(p, DhcpPacket.Nak, 0);
                }
                offers.Remove(mac);
                l = new Lease();
                l.Ip = p.Ciaddr;
                l.ExpiresUtc = DateTime.UtcNow.AddSeconds(leaseSeconds);
                leases[mac] = l;
                Log("ACK      xid=" + p.Xid.ToString("X8") + " -> " + DhcpPacket.UIntToIp(l.Ip) +
                    " bitis " + l.ExpiresUtc.ToString("HH:mm:ss") + " UTC");
                return MakeReply(p, DhcpPacket.Ack, l.Ip);
            }
            if (p.MessageType == DhcpPacket.Release)
            {
                Lease l;
                if (leases.TryGetValue(mac, out l) && l.Ip == p.Ciaddr)
                {
                    leases.Remove(mac);
                    Log("RELEASE  mac=" + mac + " " + DhcpPacket.UIntToIp(l.Ip) + " havuza iade edildi");
                }
                else Log("RELEASE  mac=" + mac + " kiralama bulunamadi, yok sayildi");
            }
        }
        return null;
    }

    DhcpPacket MakeReply(DhcpPacket req, byte type, uint ip)
    {
        DhcpPacket r = new DhcpPacket();
        r.Op = DhcpPacket.BootReply;
        r.MessageType = type;
        r.Xid = req.Xid;
        r.Yiaddr = ip;
        r.Siaddr = DhcpPacket.IpToUInt(Ip);
        r.Chaddr = req.Chaddr;
        r.Mask = mask;
        r.Gateway = gateway;
        r.LeaseSeconds = (uint)leaseSeconds;
        return r;
    }

    uint FindFreeIp(string mac)
    {
        Lease l;
        if (leases.TryGetValue(mac, out l)) return l.Ip;      // ayni MAC ayni IP'yi alir
        uint o;
        if (offers.TryGetValue(mac, out o)) return o;
        for (uint ip = poolStart; ip <= poolEnd; ip++)
        {
            bool used = offers.ContainsValue(ip);
            foreach (Lease x in leases.Values) if (x.Ip == ip) used = true;
            if (!used) return ip;
        }
        return 0;
    }

    void RemoveExpired()
    {
        List<string> expired = new List<string>();
        foreach (KeyValuePair<string, Lease> kv in leases)
            if (kv.Value.ExpiresUtc <= DateTime.UtcNow) expired.Add(kv.Key);
        foreach (string mac in expired)
        {
            Log("EXPIRE   mac=" + mac + " " + DhcpPacket.UIntToIp(leases[mac].Ip) + " havuza dondu");
            leases.Remove(mac);
        }
    }

    protected override bool HandleCommand(string line)
    {
        if (line != "show leases") return false;
        lock (sync)
        {
            RemoveExpired();
            if (leases.Count == 0) { Console.WriteLine("(aktif kiralama yok)"); return true; }
            Console.WriteLine(string.Format("{0,-18}{1,-16}{2}", "MAC", "IP", "BITIS (UTC)"));
            foreach (KeyValuePair<string, Lease> kv in leases)
                Console.WriteLine(string.Format("{0,-18}{1,-16}{2:yyyy-MM-dd HH:mm:ss}",
                    kv.Key, DhcpPacket.UIntToIp(kv.Value.Ip), kv.Value.ExpiresUtc));
        }
        return true;
    }

    protected override void OnExit()
    {
        running = false;
        udp.Close();
    }

    static readonly object consoleLock = new object();

    static void Log(string msg)
    {
        lock (consoleLock)
        {
            Console.WriteLine();
            Console.WriteLine("[" + DateTime.UtcNow.ToString("HH:mm:ss") + "] " + msg);
            Console.Write("> ");
        }
    }
}
