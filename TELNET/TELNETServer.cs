// TELNETServer - BSM317 Computer Networks project, TELNET module
// Compile: csc TELNETServer.cs        (C# 5 compatible, single file)
// Run    : TELNETServer [ip] [port]
//
// Class structure follows the project document:
//   Host  ->  StaticHost  ->  TELNETServer
//   TelnetSession = one connected TELNET client

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

// ---------------------------------------------------------------------------
// Host: a command line application with an IP address.
// ---------------------------------------------------------------------------
class Host
{
    public const string Prompt = ">";

    public IPAddress IP = IPAddress.Any;

    // Several threads write to the screen, so only one may write at a time.
    private readonly object consoleLock = new object();

    // Runs one command and returns the text to show (null = nothing to show).
    // Used both for the keyboard and for commands that arrive over TELNET.
    // "exit" is set to true when the command is exit or quit.
    public string Execute(string line, out bool exit)
    {
        exit = false;
        line = line.Trim();
        if (line.Length == 0)
            return null;

        // Split into the command word and the rest of the line.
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

    // Reads commands from the keyboard until exit or quit.
    public void RunConsole()
    {
        bool exit = false;
        WriteConsole(Prompt);
        while (!exit)
        {
            string line = Console.ReadLine();
            if (line == null)       // keyboard input was closed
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

    // Shows an event on its own line and then shows the prompt again.
    public void LogEvent(string text)
    {
        WriteConsole(Environment.NewLine + text + Environment.NewLine + Prompt);
    }
}

// ---------------------------------------------------------------------------
// StaticHost: a Host with a fixed IP address.
// Priority: command line argument > configuration file > default in the code.
// ---------------------------------------------------------------------------
class StaticHost : Host
{
    protected readonly Dictionary<string, string> Config =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // Reads "key=value" lines. Empty lines and lines starting with # are skipped.
    protected void LoadConfig(string fileName)
    {
        // The file is searched for next to the .exe file.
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

    // Accepts only IPv4 addresses inside 127.0.0.0/8.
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

// ---------------------------------------------------------------------------
// TELNETServer: a StaticHost that accepts TELNET connections over TCP.
// ---------------------------------------------------------------------------
class TELNETServer : StaticHost
{
    // Default values, used when neither an argument nor the .conf file sets them.
    const string DefaultIP = "127.0.0.1";
    const string DefaultPort = "23";

    public int Port;
    public bool OfferEcho;          // offer the ECHO option when a client connects
    public bool LogNegotiation;     // show option messages (DO, WILL...) on screen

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
        catch (SocketException ex)  // for example the port is already in use
        {
            Console.WriteLine("Cannot listen on {0}:{1} - {2}", server.IP, server.Port, ex.Message);
            return 1;
        }

        server.RunConsole();        // returns after exit or quit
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
        listener.Start();           // bind + listen
        running = true;
        Console.WriteLine("TELNET listening on {0}:{1}", IP, Port);

        // Accepting runs in its own thread, so the keyboard keeps working.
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
                client = listener.AcceptTcpClient();    // waits for a client
            }
            catch (Exception)
            {
                if (!running)
                    return;         // Stop() closed the listener
                Thread.Sleep(100);
                continue;
            }

            // Every client gets its own thread: many clients at the same time.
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

            // Read what the client still sends, so that "Bye" is not lost.
            client.ReceiveTimeout = 1000;
            byte[] rest = new byte[256];
            for (int i = 0; i < 20 && client.GetStream().Read(rest, 0, rest.Length) > 0; i++) { }
        }
        catch (IOException) { }                 // connection was lost
        catch (SocketException) { }
        catch (ObjectDisposedException) { }     // server is closing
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

// ---------------------------------------------------------------------------
// TelnetSession: the TELNET protocol (RFC 854) for one client.
// ---------------------------------------------------------------------------
class TelnetSession
{
    // TELNET commands (RFC 854)
    const byte IAC = 255;       // Interpret As Command: a command follows
    const byte DONT = 254;      // "do not use this option"
    const byte DO = 253;        // "please use this option"
    const byte WONT = 252;      // "I will not use this option"
    const byte WILL = 251;      // "I want to use this option"
    const byte SB = 250;        // start of subnegotiation
    const byte SE = 240;        // end of subnegotiation

    // TELNET options supported by this server
    const byte ECHO = 1;        // RFC 857: the server echoes typed characters
    const byte SGA = 3;         // RFC 858: Suppress Go Ahead (send key by key)

    const int MaxLineLength = 1024;

    private readonly TELNETServer server;
    private readonly NetworkStream stream;
    private readonly string remote;

    // The TELNET client on this computer uses the same code page as the console.
    private readonly Encoding encoding = Console.OutputEncoding;

    private readonly bool[] offered = new bool[256];    // we sent WILL
    private readonly bool[] enabled = new bool[256];    // client answered DO

    private readonly List<byte> line = new List<byte>();    // line being typed
    private bool lastWasCR;

    public TelnetSession(TELNETServer server, NetworkStream stream, string remote)
    {
        this.server = server;
        this.stream = stream;
        this.remote = remote;
    }

    // Main loop. Returns when the client leaves or sends exit/quit.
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
                return;                     // client closed the connection

            if (b == IAC)
            {
                if (!HandleCommand())
                    return;
            }
            else if (!HandleData((byte)b))
                return;
        }
    }

    // ----- Option negotiation ----------------------------------------------

    // Handles what follows an IAC byte. Returns false if the connection closed.
    bool HandleCommand()
    {
        int command = stream.ReadByte();
        if (command < 0)
            return false;

        if (command == IAC)                 // IAC IAC = the data byte 255
            return HandleData(IAC);

        if (command == SB)
            return SkipSubnegotiation();

        if (command < WILL)                 // NOP, AYT...: no option byte, ignored
            return true;

        int option = stream.ReadByte();     // WILL, WONT, DO, DONT: 3 bytes
        if (option < 0)
            return false;
        LogOption("received", (byte)command, (byte)option);

        switch ((byte)command)
        {
            case DO:                        // client wants US to use the option
                if (option != ECHO && option != SGA)
                    SendOption(WONT, (byte)option);     // not supported
                else if (!enabled[option])
                {
                    // If we offered it, this DO is the answer: do not reply,
                    // otherwise both sides would answer each other forever.
                    if (!offered[option])
                        Offer((byte)option);
                    enabled[option] = true;
                }
                break;

            case DONT:                      // client does not want the option
                if (enabled[option])
                    SendOption(WONT, (byte)option);
                enabled[option] = false;
                offered[option] = false;
                break;

            case WILL:                      // client wants to use an option itself
                SendOption(DONT, (byte)option);         // none are supported
                break;

            case WONT:                      // already off, nothing to do
                break;
        }
        return true;
    }

    // Skips everything up to IAC SE.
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

    // Builds and sends a 3 byte option message: IAC, command, option.
    void SendOption(byte command, byte option)
    {
        byte[] packet = new byte[3];
        packet[0] = IAC;
        packet[1] = command;        // WILL, WONT, DO or DONT
        packet[2] = option;         // ECHO, SGA...
        stream.Write(packet, 0, packet.Length);
        LogOption("sent", command, option);
    }

    void LogOption(string direction, byte command, byte option)
    {
        if (!server.LogNegotiation)
            return;
        string[] names = { "WILL", "WONT", "DO", "DONT" };      // 251..254
        string optionName = option == ECHO ? "ECHO" : option == SGA ? "SGA" : option.ToString();
        server.LogEvent(string.Format("[{0}] TELNET ({1}) {2}: IAC {3} {4}",
            server.IP, remote, direction, names[command - WILL], optionName));
    }

    // ----- Data: characters typed by the user -------------------------------

    // Handles one normal character. Returns false after exit or quit.
    bool HandleData(byte b)
    {
        // Enter arrives as CR LF (Windows) or CR NUL. The line was already
        // processed at CR, so the second byte is ignored.
        bool secondByteOfEnter = lastWasCR && (b == '\n' || b == 0);
        lastWasCR = (b == '\r');
        if (secondByteOfEnter)
            return true;

        if (b == '\r' || b == '\n')         // Enter
        {
            Echo("\r\n");
            string text = encoding.GetString(line.ToArray());
            line.Clear();
            return ProcessLine(text);
        }

        if (b == 8 || b == 127)             // Backspace or Delete
        {
            if (line.Count > 0)
            {
                // In UTF-8 one letter can be several bytes: remove all of them.
                if (encoding.CodePage == 65001)
                    while (line.Count > 1 && (line[line.Count - 1] & 0xC0) == 0x80)
                        line.RemoveAt(line.Count - 1);
                line.RemoveAt(line.Count - 1);
                Echo("\b \b");              // go back, erase, go back
            }
            return true;
        }

        if (b < 32 || line.Count >= MaxLineLength)
            return true;                    // other control characters: ignored

        line.Add(b);
        if (enabled[ECHO])
            SendData(new byte[] { b });     // echo the same byte back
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
            SendText(result + "\r\n");      // TELNET lines end with CR LF
        SendText(Host.Prompt);
        return true;
    }

    // Echo only if the client asked for it (DO ECHO).
    void Echo(string text)
    {
        if (enabled[ECHO])
            SendText(text);
    }

    void SendText(string text)
    {
        SendData(encoding.GetBytes(text));
    }

    // Sends data. A data byte 255 is sent twice so it is not taken for IAC.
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
