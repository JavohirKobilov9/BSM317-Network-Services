using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

class Host
{
    public const string Prompt = ">";

    public IPAddress IP = IPAddress.Any;

    private readonly object consoleLock = new object();

    public string Execute(string line, out bool exit)
    {
        exit = false;
        line = line.Trim();
        if (line.Length == 0)
            return null;

        string[] parts = line.Split(new char[] { ' ' }, 2);
        string command = parts[0].ToLowerInvariant();
        string argument = parts.Length > 1 ? parts[1].Trim() : "";

        switch (command)
        {
            case "show":
                if (argument.ToLowerInvariant() == "ip")
                    return IP.ToString();
                break;
            case "echo":
                return argument;
            case "exit":
            case "quit":
                if (argument.Length == 0)
                {
                    exit = true;
                    return null;
                }
                break;
        }
        return "Unknown command: " + line;
    }

    public void RunConsole()
    {
        bool exit = false;
        WriteConsole(Prompt);
        while (!exit)
        {
            string line = Console.ReadLine();
            if (line == null)
                break;

            string result = Execute(line, out exit);
            if (result != null)
                WriteConsole(result + Environment.NewLine);
            if (!exit)
                WriteConsole(Prompt);
        }
    }

    public void WriteConsole(string text)
    {
        lock (consoleLock)
            Console.Write(text);
    }

    public void LogEvent(string text)
    {
        WriteConsole(Environment.NewLine + text + Environment.NewLine + Prompt);
    }
}

class StaticHost : Host
{
    protected readonly Dictionary<string, string> Config =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    protected void LoadConfig(string fileName)
    {
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
        if (!File.Exists(path))
        {
            Console.WriteLine("{0} not found, using default values.", fileName);
            return;
        }

        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            int equals = line.IndexOf('=');
            if (line.StartsWith("#") || equals < 1)
                continue;
            Config[line.Substring(0, equals).Trim()] = line.Substring(equals + 1).Trim();
        }
    }

    protected string GetConfig(string key, string defaultValue)
    {
        string value;
        return Config.TryGetValue(key, out value) ? value : defaultValue;
    }

    protected bool GetConfigBool(string key, bool defaultValue)
    {
        bool value;
        string text = GetConfig(key, defaultValue.ToString());
        if (!bool.TryParse(text, out value))
            throw new ArgumentException(key + " must be true or false: " + text);
        return value;
    }

    protected static IPAddress ParseIP(string text)
    {
        IPAddress address;
        if (text.Split('.').Length != 4
            || !IPAddress.TryParse(text, out address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || address.GetAddressBytes()[0] != 127)
            throw new ArgumentException("IP address must be in 127.0.0.0/8: " + text);
        return address;
    }
}

class TELNETServer : StaticHost
{
    const string DefaultIP = "127.0.0.1";
    const string DefaultPort = "23";

    public int Port;
    public bool OfferEcho;
    public bool LogNegotiation;

    private TcpListener listener;
    private volatile bool running;
    private readonly List<TcpClient> clients = new List<TcpClient>();

    static int Main(string[] args)
    {
        TELNETServer server = new TELNETServer();
        try
        {
            server.Configure(args);
            server.Start();
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine("Error: " + ex.Message);
            Console.WriteLine("Usage: TELNETServer [ip] [port]");
            return 1;
        }
        catch (SocketException ex)
        {
            Console.WriteLine("Cannot listen on {0}:{1} - {2}", server.IP, server.Port, ex.Message);
            return 1;
        }

        server.RunConsole();
        server.Stop();
        return 0;
    }

    void Configure(string[] args)
    {
        LoadConfig("TELNETServer.conf");

        IP = ParseIP(args.Length > 0 ? args[0] : GetConfig("ip", DefaultIP));

        string portText = args.Length > 1 ? args[1] : GetConfig("port", DefaultPort);
        if (!int.TryParse(portText, out Port) || Port < 1 || Port > 65535)
            throw new ArgumentException("Port must be between 1 and 65535: " + portText);

        OfferEcho = GetConfigBool("offer_echo", true);
        LogNegotiation = GetConfigBool("log_negotiation", false);
    }

    void Start()
    {
        listener = new TcpListener(IP, Port);
        listener.Start();
        running = true;
        Console.WriteLine("TELNET listening on {0}:{1}", IP, Port);

        Thread thread = new Thread(AcceptLoop);
        thread.IsBackground = true;
        thread.Start();
    }

    void AcceptLoop()
    {
        while (running)
        {
            TcpClient client;
            try
            {
                client = listener.AcceptTcpClient();
            }
            catch (Exception)
            {
                if (!running)
                    return;
                Thread.Sleep(100);
                continue;
            }

            Thread thread = new Thread(ServeClient);
            thread.IsBackground = true;
            thread.Start(client);
        }
    }

    void ServeClient(object state)
    {
        TcpClient client = (TcpClient)state;
        lock (clients)
            clients.Add(client);

        string remote = "?";
        try
        {
            remote = client.Client.RemoteEndPoint.ToString();
            LogEvent(string.Format("Accepted {0} on {1}:{2}", remote, IP, Port));
            new TelnetSession(this, client.GetStream(), remote).Run();
            client.Client.Shutdown(SocketShutdown.Send);

            client.ReceiveTimeout = 1000;
            byte[] rest = new byte[256];
            for (int i = 0; i < 20 && client.GetStream().Read(rest, 0, rest.Length) > 0; i++) { }
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        finally
        {
            client.Close();
            lock (clients)
                clients.Remove(client);
            if (running)
                LogEvent("Closed " + remote);
        }
    }

    void Stop()
    {
        running = false;
        listener.Stop();
        lock (clients)
            foreach (TcpClient client in clients)
                client.Close();
    }
}

class TelnetSession
{
    const byte IAC = 255;
    const byte DONT = 254;
    const byte DO = 253;
    const byte WONT = 252;
    const byte WILL = 251;
    const byte SB = 250;
    const byte SE = 240;

    const byte ECHO = 1;
    const byte SGA = 3;

    const int MaxLineLength = 1024;

    private readonly TELNETServer server;
    private readonly NetworkStream stream;
    private readonly string remote;

    private readonly Encoding encoding = Console.OutputEncoding;

    private readonly bool[] offered = new bool[256];
    private readonly bool[] enabled = new bool[256];

    private readonly List<byte> line = new List<byte>();
    private bool lastWasCR;

    public TelnetSession(TELNETServer server, NetworkStream stream, string remote)
    {
        this.server = server;
        this.stream = stream;
        this.remote = remote;
    }

    public void Run()
    {
        if (server.OfferEcho)
        {
            Offer(ECHO);
            Offer(SGA);
        }
        SendText(Host.Prompt);

        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0)
                return;

            if (b == IAC)
            {
                if (!HandleCommand())
                    return;
            }
            else if (!HandleData((byte)b))
                return;
        }
    }

    bool HandleCommand()
    {
        int command = stream.ReadByte();
        if (command < 0)
            return false;

        if (command == IAC)
            return HandleData(IAC);

        if (command == SB)
            return SkipSubnegotiation();

        if (command < WILL)
            return true;

        int option = stream.ReadByte();
        if (option < 0)
            return false;
        LogOption("received", (byte)command, (byte)option);

        switch ((byte)command)
        {
            case DO:
                if (option != ECHO && option != SGA)
                    SendOption(WONT, (byte)option);
                else if (!enabled[option])
                {
                    if (!offered[option])
                        Offer((byte)option);
                    enabled[option] = true;
                }
                break;

            case DONT:
                if (enabled[option])
                    SendOption(WONT, (byte)option);
                enabled[option] = false;
                offered[option] = false;
                break;

            case WILL:
                SendOption(DONT, (byte)option);
                break;

            case WONT:
                break;
        }
        return true;
    }

    bool SkipSubnegotiation()
    {
        while (true)
        {
            int b = stream.ReadByte();
            if (b == IAC)
            {
                b = stream.ReadByte();
                if (b == SE)
                    return true;
            }
            if (b < 0)
                return false;
        }
    }

    void Offer(byte option)
    {
        offered[option] = true;
        SendOption(WILL, option);
    }

    void SendOption(byte command, byte option)
    {
        byte[] packet = new byte[3];
        packet[0] = IAC;
        packet[1] = command;
        packet[2] = option;
        stream.Write(packet, 0, packet.Length);
        LogOption("sent", command, option);
    }

    void LogOption(string direction, byte command, byte option)
    {
        if (!server.LogNegotiation)
            return;
        string[] names = { "WILL", "WONT", "DO", "DONT" };
        string optionName = option == ECHO ? "ECHO" : option == SGA ? "SGA" : option.ToString();
        server.LogEvent(string.Format("[{0}] TELNET ({1}) {2}: IAC {3} {4}",
            server.IP, remote, direction, names[command - WILL], optionName));
    }

    bool HandleData(byte b)
    {
        bool secondByteOfEnter = lastWasCR && (b == '\n' || b == 0);
        lastWasCR = (b == '\r');
        if (secondByteOfEnter)
            return true;

        if (b == '\r' || b == '\n')
        {
            Echo("\r\n");
            string text = encoding.GetString(line.ToArray());
            line.Clear();
            return ProcessLine(text);
        }

        if (b == 8 || b == 127)
        {
            if (line.Count > 0)
            {
                if (encoding.CodePage == 65001)
                    while (line.Count > 1 && (line[line.Count - 1] & 0xC0) == 0x80)
                        line.RemoveAt(line.Count - 1);
                line.RemoveAt(line.Count - 1);
                Echo("\b \b");
            }
            return true;
        }

        if (b < 32 || line.Count >= MaxLineLength)
            return true;

        line.Add(b);
        if (enabled[ECHO])
            SendData(new byte[] { b });
        return true;
    }

    bool ProcessLine(string text)
    {
        if (text.Trim().Length > 0)
            server.LogEvent(string.Format("[{0}] TELNET ({1}): {2}", server.IP, remote, text));

        bool exit;
        string result = server.Execute(text, out exit);
        if (exit)
        {
            SendText("Bye\r\n");
            return false;
        }
        if (result != null)
            SendText(result + "\r\n");
        SendText(Host.Prompt);
        return true;
    }

    void Echo(string text)
    {
        if (enabled[ECHO])
            SendText(text);
    }

    void SendText(string text)
    {
        SendData(encoding.GetBytes(text));
    }

    void SendData(byte[] data)
    {
        List<byte> packet = new List<byte>();
        foreach (byte b in data)
        {
            packet.Add(b);
            if (b == IAC)
                packet.Add(IAC);
        }
        stream.Write(packet.ToArray(), 0, packet.Count);
    }
}
