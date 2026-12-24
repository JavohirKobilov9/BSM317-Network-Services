using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

class DNSServer
{
  
    static string sunucuIp = "127.0.0.3";
    
    static Dictionary<string, string> aKayitlari =
        new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);

   
    static Dictionary<string, string> nsKayitlari =
        new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);

    static void Main(string[] args)
    {
        AyarlariOku();

        UdpClient udp = new UdpClient(
            new IPEndPoint(
                IPAddress.Parse(sunucuIp), 53));

        Console.WriteLine(
            "DNS sunucusu " + sunucuIp +
            ":53 adresinde dinliyor.");

        while (true)
        {
            IPEndPoint istemciAdresi =
                new IPEndPoint(IPAddress.Any, 0);

            byte[] gelenPaket =
                udp.Receive(ref istemciAdresi);

            try
            {
                byte[] cevapPaketi =
                    CevapOlustur(gelenPaket);

                udp.Send(
                    cevapPaketi,
                    cevapPaketi.Length,
                    istemciAdresi);

                Console.WriteLine(
                    "DNS sorgusu alındı: " +
                    istemciAdresi);
            }
            catch
            {
                Console.WriteLine(
                    "Geçersiz DNS paketi alındı.");
            }
        }
    }

    static void AyarlariOku()
    {
        if (!File.Exists("DNSServer.conf"))
        {
            Console.WriteLine(
                "Uyarı: DNSServer.conf bulunamadı.");
            return;
        }

        string[] satirlar =
            File.ReadAllLines("DNSServer.conf");

        foreach (string satir in satirlar)
        {
            string temizSatir = satir.Trim();

            if (temizSatir == "" ||
                temizSatir.StartsWith("#"))
                continue;

            string[] parcalar =
                temizSatir.Split(
                    new char[] { '=' }, 2);

            if (parcalar.Length < 2)
                continue;

            string anahtar =
                parcalar[0].Trim().ToLower();

            string[] degerler =
                parcalar[1].Trim().Split(
                    new char[] { ' ' },
                    StringSplitOptions.RemoveEmptyEntries);

            if (anahtar == "ip" &&
                degerler.Length >= 1)
            {
                sunucuIp = degerler[0];
            }
            else if (anahtar == "a" &&
                     degerler.Length >= 2)
            {
                aKayitlari[degerler[0]] =
                    degerler[1];
            }
            else if (anahtar == "ns" &&
                     degerler.Length >= 2)
            {
                nsKayitlari[degerler[0]] =
                    degerler[1];
            }
        }
    }

    static byte[] CevapOlustur(byte[] sorgu)
    {
        int konum = 12;

        string sorguAdi =
            AlanAdiniOku(sorgu, ref konum);

        ushort sorguKimligi =
            (ushort)((sorgu[0] << 8) | sorgu[1]);

        ushort sorguTuru =
            (ushort)((sorgu[konum] << 8) |
                     sorgu[konum + 1]);

        List<byte> cevap =
            new List<byte>();

        IkiBaytEkle(cevap, sorguKimligi);
        IkiBaytEkle(cevap, 0x8400);
        IkiBaytEkle(cevap, 1);

        bool kayitBulundu =
            (sorguTuru == 1 &&
             aKayitlari.ContainsKey(sorguAdi))
            ||
            (sorguTuru == 2 &&
             nsKayitlari.ContainsKey(sorguAdi));

        IkiBaytEkle(
            cevap,
            (ushort)(kayitBulundu ? 1 : 0));

        IkiBaytEkle(cevap, 0);
        IkiBaytEkle(cevap, 0);
        IkiBaytEkle(cevap, 0);

        cevap.AddRange(AlanAdiPaketineCevir(sorguAdi));
        IkiBaytEkle(cevap, sorguTuru);
        IkiBaytEkle(cevap, 1);

        if (!kayitBulundu)
        {
            cevap[3] = 3;
            return cevap.ToArray();
        }

        string deger;

        if (sorguTuru == 1)
            deger = aKayitlari[sorguAdi];
        else
            deger = nsKayitlari[sorguAdi];

        // Cevap kaydı
        cevap.Add(0xC0);
        cevap.Add(0x0C);

        IkiBaytEkle(cevap, sorguTuru);
        IkiBaytEkle(cevap, 1);
        DortBaytEkle(cevap, 60);

        byte[] veri;

        if (sorguTuru == 1)
            veri = IpAdresiniPaketeCevir(deger);
        else
            veri = AlanAdiPaketineCevir(deger);

        IkiBaytEkle(
            cevap,
            (ushort)veri.Length);

        cevap.AddRange(veri);

        return cevap.ToArray();
    }

    static string AlanAdiniOku(
        byte[] veri,
        ref int konum)
    {
        StringBuilder alanAdi =
            new StringBuilder();

        while (konum < veri.Length)
        {
            int uzunluk = veri[konum++];

            if (uzunluk == 0)
                break;

            if (alanAdi.Length > 0)
                alanAdi.Append(".");

            alanAdi.Append(
                Encoding.ASCII.GetString(
                    veri,
                    konum,
                    uzunluk));

            konum += uzunluk;
        }

        return alanAdi.ToString();
    }

    static byte[] AlanAdiPaketineCevir(
        string alanAdi)
    {
        List<byte> sonuc =
            new List<byte>();

        string[] parçalar =
            alanAdi.TrimEnd('.').Split('.');

        foreach (string parça in parçalar)
        {
            byte[] veri =
                Encoding.ASCII.GetBytes(parça);

            sonuc.Add((byte)veri.Length);
            sonuc.AddRange(veri);
        }

        sonuc.Add(0);
        return sonuc.ToArray();
    }

    static byte[] IpAdresiniPaketeCevir(
        string ipAdresi)
    {
        string[] parçalar =
            ipAdresi.Split('.');

        byte[] sonuc = new byte[4];

        for (int i = 0; i < 4; i++)
            sonuc[i] =
                Byte.Parse(parçalar[i]);

        return sonuc;
    }

    static void IkiBaytEkle(
        List<byte> liste,
        ushort deger)
    {
        liste.Add((byte)(deger >> 8));
        liste.Add((byte)deger);
    }

    static void DortBaytEkle(
        List<byte> liste,
        uint deger)
    {
        liste.Add((byte)(deger >> 24));
        liste.Add((byte)(deger >> 16));
        liste.Add((byte)(deger >> 8));
        liste.Add((byte)deger);
    }
}
