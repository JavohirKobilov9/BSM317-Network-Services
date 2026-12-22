// DynamicHost.cs  (C# 5)  -  tek dosya: paket + Host + DHCP istemcisi
using System;
using System.Net;
using System.Net.Sockets;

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

class DynamicHost : Host
{
    IPEndPoint server;
    UdpClient udp;
    byte[] macBytes;
    static Random rnd = new Random();
    string mask = "0.0.0.0", gateway = "0.0.0.0";
    DateTime expiresUtc;

    DynamicHost(byte[] mac, IPEndPoint server)
    {
        macBytes = mac;
        Mac = DhcpPacket.MacToString(mac);
        this.server = server;
        udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));   // 127.0.0.1:<rastgele port>
        udp.Client.ReceiveTimeout = 3000;
    }

    // Kullanim: DynamicHost.exe [MAC] [sunucuIP] [port]
    static void Main(string[] args)
    {
        byte[] mac = args.Length > 0 ? ParseMac(args[0]) : RandomMac();
        IPAddress srv = IPAddress.Parse(args.Length > 1 ? args[1] : "127.0.0.2");
        int port = args.Length > 2 ? int.Parse(args[2]) : 6767;
        DynamicHost h = new DynamicHost(mac, new IPEndPoint(srv, port));
        Console.WriteLine("DynamicHost  MAC " + h.Mac + "  IP " + h.Ip + "  sunucu " + h.server);
        h.Run();
    }

    static byte[] ParseMac(string s)
    {
        string[] parts = s.Split(':', '-');
        if (parts.Length != 6) throw new ArgumentException("MAC bicimi: AA:BB:CC:DD:EE:FF");
        byte[] m = new byte[6];
        for (int i = 0; i < 6; i++) m[i] = Convert.ToByte(parts[i], 16);
        return m;
    }

    static byte[] RandomMac()
    {
        byte[] m = new byte[6];
        rnd.NextBytes(m);
        m[0] = (byte)((m[0] & 0xFE) | 0x02);   // unicast + yerel yonetimli
        return m;
    }

    protected override bool HandleCommand(string line)
    {
        if (line == "dhcp") Dhcp();
        else if (line == "dhcp renew") Renew();
        else if (line == "dhcp release") Release();
        else return false;
        return true;
    }

    protected override void ShowIp()
    {
        Console.WriteLine("IP: " + Ip + "  Mask: " + mask + "  GW: " + gateway + "  MAC: " + Mac);
        if (Ip != "0.0.0.0") Console.WriteLine("Lease bitis: " + expiresUtc.ToString("yyyy-MM-dd HH:mm:ss") + " UTC");
    }

    void Dhcp()
    {
        uint xid = (uint)rnd.Next();
        Console.WriteLine("DISCOVER gonderildi xid=" + xid.ToString("X8"));
        DhcpPacket offer = SendAndWait(MakePacket(DhcpPacket.Discover, xid, 0));
        if (offer == null || offer.MessageType != DhcpPacket.Offer) { Console.WriteLine("OFFER alinamadi (sunucu calisiyor mu?)"); return; }
        Console.WriteLine("OFFER alindi: " + DhcpPacket.UIntToIp(offer.Yiaddr) + "  -> REQUEST gonderiliyor");
        DhcpPacket ack = SendAndWait(MakePacket(DhcpPacket.Request, xid, offer.Yiaddr));
        if (ack == null || ack.MessageType != DhcpPacket.Ack) { Console.WriteLine("ACK alinamadi (" + (ack == null ? "zaman asimi" : DhcpPacket.TypeName(ack.MessageType)) + ")"); return; }
        Apply(ack);
    }

    void Renew()
    {
        if (Ip == "0.0.0.0") { Console.WriteLine("Kiralama yok, once 'dhcp' calistirin."); return; }
        DhcpPacket ack = SendAndWait(MakePacket(DhcpPacket.Request, (uint)rnd.Next(), DhcpPacket.IpToUInt(Ip)));
        if (ack == null) { Console.WriteLine("Renew: zaman asimi"); return; }
        if (ack.MessageType != DhcpPacket.Ack) { Console.WriteLine("Renew reddedildi (NAK), IP birakildi."); Reset(); return; }
        Console.Write("Renew OK  ");
        Apply(ack);
    }

    void Release()
    {
        if (Ip == "0.0.0.0") { Console.WriteLine("Birakilacak IP yok."); return; }
        byte[] b = MakePacket(DhcpPacket.Release, (uint)rnd.Next(), DhcpPacket.IpToUInt(Ip)).ToBytes();
        udp.Send(b, b.Length, server);   // RELEASE'e cevap gelmez
        Console.WriteLine("RELEASE gonderildi: " + Ip + " havuza iade edildi.");
        Reset();
        ShowIp();
    }

    void Apply(DhcpPacket ack)
    {
        Ip = DhcpPacket.UIntToIp(ack.Yiaddr);
        mask = DhcpPacket.UIntToIp(ack.Mask);
        gateway = DhcpPacket.UIntToIp(ack.Gateway);
        expiresUtc = DateTime.UtcNow.AddSeconds(ack.LeaseSeconds);
        Console.WriteLine("ACK alindi (lease " + ack.LeaseSeconds + " sn)");
        ShowIp();
    }

    void Reset()
    {
        Ip = "0.0.0.0";
        mask = "0.0.0.0";
        gateway = "0.0.0.0";
    }

    DhcpPacket MakePacket(byte type, uint xid, uint ciaddr)
    {
        DhcpPacket p = new DhcpPacket();
        p.Op = DhcpPacket.BootRequest;
        p.MessageType = type;
        p.Xid = xid;
        p.Ciaddr = ciaddr;
        p.Chaddr = macBytes;
        return p;
    }

    DhcpPacket SendAndWait(DhcpPacket p)
    {
        byte[] b = p.ToBytes();
        udp.Send(b, b.Length, server);
        DateTime until = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < until)
        {
            IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
            byte[] data;
            try { data = udp.Receive(ref from); }
            catch (SocketException) { return null; }   // zaman asimi veya sunucu kapali
            DhcpPacket r = DhcpPacket.FromBytes(data);
            if (r != null && r.Op == DhcpPacket.BootReply && r.Xid == p.Xid) return r;
        }
        return null;
    }

    protected override void OnExit() { udp.Close(); }
}
