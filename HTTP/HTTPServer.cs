// HTTPServer.cs - BSM317 Bilgisayar Ağları, HTTP modülü (C# 5)
// Derleme : csc HTTPServer.cs
// Kullanım: HTTPServer [ip]      (varsayılan değerler HTTPServer.conf dosyasından okunur)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// İstek kural dışı olduğunda fırlatılır; istemciye 400 Bad Request gönderilir.
class BadRequestException : Exception
{
    public BadRequestException(string message) : base(message) { }
}

class HttpRequest
{
    public string Method;       // GET, HEAD, ...
    public string Target;       // istek satırındaki adres, ör. /logo.jpg
    public string Version;      // HTTP/1.0 ya da HTTP/1.1
    public Dictionary<string, string> Headers =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // başlık adlarında harf büyüklüğü önemsizdir
}

static class HTTPServer
{
    const int MAX_HEADER_BYTES = 16384;      // istek satırı ve başlıkların toplam üst sınırı
    const int TIMEOUT_MS = 60000;            // istemciden veri beklenecek en uzun süre

    // Varsayılan değerler (konfigürasyon dosyası ile değiştirilebilir)
    static IPAddress serverIp = IPAddress.Parse("127.0.0.4");
    static int port = 80;
    static string root = "www";
    static string index = "index.html";

    static readonly object consoleLock = new object();
    static TcpListener listener;
    static volatile bool running = true;

    static int Main(string[] args)
    {
        try
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            LoadConfig(Path.Combine(baseDir, "HTTPServer.conf"));
            if (args.Length > 0) serverIp = IPAddress.Parse(args[0]);
            if (serverIp.GetAddressBytes()[0] != 127)
                throw new FormatException("IP adresi 127.0.0.0/8 agindan olmalidir.");
            root = Path.GetFullPath(Path.Combine(baseDir, root)).TrimEnd('/', '\\');
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException("Kok dizin bulunamadi: " + root);

            listener = new TcpListener(serverIp, port);
            listener.ExclusiveAddressUse = true;     // aynı adreste ikinci sunucu açılamasın
            listener.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HTTPServer baslatilamadi: " + ex.Message);
            return 1;
        }

        Console.WriteLine("HTTP listening on {0}:{1} (Root: {2})", serverIp, port, root);

        // Bağlantılar ayrı thread'lerde, klavye komutları ana thread'de işlenir.
        Thread acceptor = new Thread(AcceptLoop);
        acceptor.IsBackground = true;
        acceptor.Start();

        CommandLoop();
        running = false;
        listener.Stop();
        return 0;
    }

    static void LoadConfig(string path)
    {
        if (!File.Exists(path)) return;      // dosya yoksa varsayılan değerler kullanılır
        foreach (string raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (line.StartsWith("#", StringComparison.Ordinal) || eq < 1) continue;
            string key = line.Substring(0, eq).Trim().ToLowerInvariant();
            string value = line.Substring(eq + 1).Trim();
            switch (key)
            {
                case "ip": serverIp = IPAddress.Parse(value); break;
                case "port": port = int.Parse(value); break;
                case "root": root = value; break;
                case "index": index = value; break;
            }
        }
    }

    // ---------------------------------------------------------------- Komutlar
    static void CommandLoop()
    {
        lock (consoleLock) Console.Write(">");
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            string cmd = line.Trim();
            string lower = cmd.ToLowerInvariant();
            if (lower == "exit" || lower == "quit") return;
            lock (consoleLock)
            {
                if (lower == "show ip") Console.WriteLine(serverIp);
                else if (lower == "echo" || lower.StartsWith("echo ", StringComparison.Ordinal))
                    Console.WriteLine(cmd.Substring(4).Trim());
                else if (cmd.Length > 0) Console.WriteLine("Bilinmeyen komut: " + cmd);
                Console.Write(">");
            }
        }
    }

    static void Log(string message)
    {
        lock (consoleLock)
        {
            Console.WriteLine();
            Console.WriteLine(message);
            Console.Write(">");
        }
    }

    // ------------------------------------------------------- Bağlantı yönetimi
    static void AcceptLoop()
    {
        while (running)
        {
            try
            {
                TcpClient client = listener.AcceptTcpClient();
                // Her bağlantı kendi thread'inde işlenir; yavaş bir istemci diğerlerini bekletmez.
                Thread worker = new Thread(delegate() { HandleClient(client); });
                worker.IsBackground = true;
                worker.Start();
            }
            catch (SocketException) { }               // tek bir bağlantının hatası sunucuyu durdurmaz
            catch (ObjectDisposedException) { return; }     // exit komutu soketi kapattı
            catch (InvalidOperationException) { return; }   // listener durduruldu
        }
    }

    // Bir bağlantıda bir istek işlenir, cevaptan sonra bağlantı kapatılır (Connection: close).
    static void HandleClient(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = TIMEOUT_MS;
                client.SendTimeout = TIMEOUT_MS;
                string remote = client.Client.RemoteEndPoint.ToString();
                NetworkStream stream = client.GetStream();
                try
                {
                    HttpRequest request = ReadRequest(stream);
                    if (request == null) return;      // istemci istek göndermeden bağlantıyı kapattı
                    HandleRequest(stream, request, remote);
                }
                catch (BadRequestException ex)
                {
                    SendError(stream, 400, "Bad Request", true);
                    Log("HTTP bad request from " + remote + " -> 400 (" + ex.Message + ")");
                }
                FinishConnection(client, stream);
            }
            catch (IOException) { }                   // zaman aşımı ya da istemci bağlantıyı kopardı
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }
    }

    // Okunmamış veri varken soket kapatılırsa TCP RST gider ve istemci cevabı göremeyebilir.
    // Bu yüzden önce gönderme yönü kapatılır (FIN), sonra kalan veri kısa süre okunup atılır.
    static void FinishConnection(TcpClient client, NetworkStream stream)
    {
        client.Client.Shutdown(SocketShutdown.Send);
        client.ReceiveTimeout = 1000;
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        byte[] buffer = new byte[4096];
        while (DateTime.UtcNow < deadline && stream.Read(buffer, 0, buffer.Length) > 0) { }
    }

    // ------------------------------------------------------ HTTP REQUEST okuma
    static HttpRequest ReadRequest(NetworkStream stream)
    {
        int budget = MAX_HEADER_BYTES;
        string line;
        do                                            // baştaki boş satırlar yok sayılır (RFC 9112)
        {
            line = ReadLine(stream, ref budget);
            if (line == null) return null;
        } while (line.Length == 0);

        // İstek satırı: METOT <boşluk> ADRES <boşluk> SÜRÜM      ör. GET /logo.jpg HTTP/1.1
        // Hatalıysa başlıklar beklenmeden 400 gönderilir (TELNET denemesinde hemen görülür).
        string[] parts = line.Split(' ');
        if (parts.Length != 3) throw new BadRequestException("istek satiri 3 parcadan olusmuyor");
        HttpRequest request = new HttpRequest();
        request.Method = parts[0];
        request.Target = parts[1];
        request.Version = parts[2];
        if (!IsToken(request.Method)) throw new BadRequestException("metot gecersiz");
        if (request.Version != "HTTP/1.1" && request.Version != "HTTP/1.0")
            throw new BadRequestException("HTTP surumu gecersiz");
        foreach (char c in request.Target)
            if (c <= 32 || c >= 127) throw new BadRequestException("adreste gecersiz karakter");

        // Başlıklar: "Ad: değer" satırları, boş satır başlıkların bittiğini gösterir.
        while (true)
        {
            line = ReadLine(stream, ref budget);
            if (line == null) throw new BadRequestException("istek yarim kaldi");
            if (line.Length == 0) break;
            int colon = line.IndexOf(':');
            if (colon < 1 || !IsToken(line.Substring(0, colon)))
                throw new BadRequestException("baslik satiri gecersiz");
            string name = line.Substring(0, colon);
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) && request.Headers.ContainsKey(name))
                throw new BadRequestException("birden fazla Host basligi");
            request.Headers[name] = line.Substring(colon + 1).Trim();
        }

        // HTTP/1.1 isteklerinde Host başlığı zorunludur (RFC 9112).
        if (request.Version == "HTTP/1.1" && !request.Headers.ContainsKey("Host"))
            throw new BadRequestException("Host basligi yok");
        return request;
    }

    // CRLF (ya da yalnızca LF) ile biten bir satır okur; hiç veri gelmeden bağlantı kapanırsa null döner.
    static string ReadLine(NetworkStream stream, ref int budget)
    {
        StringBuilder sb = new StringBuilder();
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0)
            {
                if (sb.Length == 0) return null;
                throw new BadRequestException("istek yarim kaldi");
            }
            if (--budget < 0) throw new BadRequestException("istek cok uzun");
            if (b == '\n') break;
            sb.Append((char)b);
        }
        if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
        return sb.ToString();
    }

    // Metot ve başlık adlarında kullanılabilen karakterler (RFC 9110, token)
    static bool IsToken(string s)
    {
        if (s.Length == 0) return false;
        foreach (char c in s)
        {
            bool letterOrDigit = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
            if (!letterOrDigit && "!#$%&'*+-.^_`|~".IndexOf(c) < 0) return false;
        }
        return true;
    }

    // -------------------------------------------------------- İsteği yanıtlama
    static void HandleRequest(NetworkStream stream, HttpRequest request, string remote)
    {
        string prefix = "HTTP " + request.Method + " " + request.Target + " from " + remote + " -> ";
        bool head = request.Method == "HEAD";
        if (request.Method != "GET" && !head)
        {
            SendError(stream, 501, "Not Implemented", true);     // POST, PUT vb. desteklenmiyor
            Log(prefix + "501");
            return;
        }

        string path = FindFile(DecodePath(request.Target));
        if (path == null)
        {
            SendError(stream, 404, "Not Found", !head);
            Log(prefix + "404");
            return;
        }

        byte[] body;
        try
        {
            body = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
            SendError(stream, 500, "Internal Server Error", !head);   // dosya var ama okunamıyor
            Log(prefix + "500");
            return;
        }
        SendResponse(stream, 200, "OK", ContentType(path), body, !head);
        Log(prefix + "200 (" + (head ? 0 : body.Length) + " bytes)");
    }

    // "/a%20b.html?x=1" -> "/a b.html"
    static string DecodePath(string target)
    {
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))    // http://www.ex/yol biçimi
        {
            int slash = target.IndexOf('/', 7);
            target = slash < 0 ? "/" : target.Substring(slash);
        }
        if (target[0] != '/') throw new BadRequestException("adres / ile baslamiyor");
        int query = target.IndexOfAny(new char[] { '?', '#' });
        if (query >= 0) target = target.Substring(0, query);
        for (int i = 0; i < target.Length; i++)
            if (target[i] == '%' && (i + 2 >= target.Length
                || !Uri.IsHexDigit(target[i + 1]) || !Uri.IsHexDigit(target[i + 2])))
                throw new BadRequestException("adreste hatali % kodlamasi");
        string path = Uri.UnescapeDataString(target);
        if (path.IndexOf('\0') >= 0) throw new BadRequestException("adreste gecersiz karakter");
        return path;
    }

    // İstenen adresin diskteki dosyasını bulur; dosya yoksa ya da kök dizinin dışındaysa null döner.
    static string FindFile(string urlPath)
    {
        if (urlPath.EndsWith("/", StringComparison.Ordinal)) urlPath += index;    // "/" -> "/index.html"
        try
        {
            string full = Path.GetFullPath(root + urlPath.Replace('/', Path.DirectorySeparatorChar));
            // "/../gizli.txt" gibi adreslerle kök dizinin dışına çıkılması engellenir.
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
            return File.Exists(full) ? full : null;
        }
        catch (ArgumentException) { return null; }        // Windows'ta dosya adında olamayacak karakter
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }

    static string ContentType(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".html":
            case ".htm": return "text/html; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".js": return "text/javascript; charset=utf-8";
            case ".txt": return "text/plain; charset=utf-8";
            case ".jpg":
            case ".jpeg": return "image/jpeg";
            case ".png": return "image/png";
            case ".gif": return "image/gif";
            case ".svg": return "image/svg+xml";
            case ".ico": return "image/x-icon";
            default: return "application/octet-stream";
        }
    }

    // -------------------------------------------------- HTTP RESPONSE hazırlama
    // Bütün cevaplar (200, 400, 404, 500, 501) burada hazırlanır.
    static void SendResponse(NetworkStream stream, int status, string reason,
                             string contentType, byte[] body, bool sendBody)
    {
        StringBuilder h = new StringBuilder();
        h.Append("HTTP/1.1 " + status + " " + reason + "\r\n");                    // durum satırı
        h.Append("Date: " + DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture) + "\r\n");
        h.Append("Server: HTTPServer\r\n");
        h.Append("Content-Type: " + contentType + "\r\n");                         // gövdenin türü
        h.Append("Content-Length: " + body.Length + "\r\n");                       // gövdenin byte sayısı
        h.Append("Connection: close\r\n");                                         // cevaptan sonra kapatılacak
        h.Append("\r\n");                                                          // boş satır: başlıklar bitti

        byte[] header = Encoding.ASCII.GetBytes(h.ToString());
        stream.Write(header, 0, header.Length);
        if (sendBody) stream.Write(body, 0, body.Length);       // HEAD isteğinde gövde gönderilmez
    }

    static void SendError(NetworkStream stream, int status, string reason, bool sendBody)
    {
        string title = status + " " + reason;
        string html = "<!DOCTYPE html>\r\n<html><head><title>" + title + "</title></head>"
                    + "<body><h1>" + title + "</h1></body></html>\r\n";
        SendResponse(stream, status, reason, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), sendBody);
    }
}
