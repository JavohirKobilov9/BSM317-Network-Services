using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal sealed class LogServer
{
    private readonly UdpClient socket;
    private readonly IPAddress localIp;
    private readonly int maxLogs;
    private readonly Queue<string> logs = new Queue<string>();
    private readonly object consoleLock = new object();
    private volatile bool stopping;

    private LogServer(UdpClient socket, IPAddress localIp, int maxLogs)
    {
        this.socket = socket;
        this.localIp = localIp;
        this.maxLogs = maxLogs;
    }

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        try
        {
            if (args.Length > 1)
            {
                throw new FormatException("Usage: LogServer.exe [loopback-ip]");
            }

            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "ip", "127.0.0.5" },
                { "port", "5514" },
                { "max_logs", "200" }
            };
            ReadConfig(settings, "LogServer.conf");

            IPAddress ip = ParseLoopback(args.Length == 1 ? args[0] : settings["ip"]);
            int port = ReadNumber(settings, "port", 1, 65535);
            int limit = ReadNumber(settings, "max_logs", 1, int.MaxValue);

            using (var socket = new UdpClient(new IPEndPoint(ip, port)))
            {
                Console.WriteLine("LogServer listening on {0}:{1} (UDP)", ip, port);
                var server = new LogServer(socket, ip, limit);
                server.Run();
            }
            return 0;
        }
        catch (FormatException error)
        {
            Console.Error.WriteLine(error.Message);
        }
        catch (IOException error)
        {
            Console.Error.WriteLine(error.Message);
        }
        catch (UnauthorizedAccessException error)
        {
            Console.Error.WriteLine(error.Message);
        }
        catch (SocketException error)
        {
            Console.Error.WriteLine("Cannot start LogServer: " + error.Message);
        }
        return 1;
    }

    private void Run()
    {
        var receiver = new Thread(ReceiveLogs);
        receiver.Start();
        try
        {
            RunConsole();
        }
        finally
        {
            stopping = true;
            socket.Close();
            receiver.Join();
        }
    }

    private void ReceiveLogs()
    {
        var source = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!stopping)
            {
                byte[] datagram = socket.Receive(ref source);
                string message = Encoding.UTF8.GetString(datagram);
                string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                string record = string.Format("[{0}] host={1} msg={2}", timestamp, source.Address, message);

                lock (consoleLock)
                {
                    if (logs.Count == maxLogs)
                    {
                        logs.Dequeue();
                    }
                    logs.Enqueue(record);
                    Console.WriteLine();
                    Console.WriteLine(record);
                    Console.Write("> ");
                }
            }
        }
        catch (SocketException error)
        {
            if (!stopping)
            {
                lock (consoleLock)
                {
                    Console.Error.WriteLine("UDP receive failed: " + error.Message);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Closing the socket unblocks Receive when the console exits.
        }
    }

    private void RunConsole()
    {
        while (true)
        {
            lock (consoleLock)
            {
                Console.Write("> ");
            }
            string line = Console.ReadLine();
            if (line == null)
            {
                return;
            }

            line = line.Trim();
            string command = line.ToLowerInvariant();
            if (command == "exit" || command == "quit")
            {
                return;
            }

            lock (consoleLock)
            {
                if (command == "show ip")
                {
                    Console.WriteLine("IP: " + localIp);
                }
                else if (command == "show logs")
                {
                    if (logs.Count == 0)
                    {
                        Console.WriteLine("No logs.");
                    }
                    foreach (string record in logs)
                    {
                        Console.WriteLine(record);
                    }
                }
                else if (command == "echo" || command.StartsWith("echo ", StringComparison.Ordinal))
                {
                    Console.WriteLine(line.Substring(4).TrimStart());
                }
                else if (command.Length != 0)
                {
                    Console.WriteLine("Commands: show ip, echo <message>, show logs, exit, quit");
                }
            }
        }
    }

    private static int ReadNumber(Dictionary<string, string> settings, string key, int minimum, int maximum)
    {
        int value;
        if (!int.TryParse(settings[key], NumberStyles.None, CultureInfo.InvariantCulture, out value)
            || value < minimum || value > maximum)
        {
            throw new FormatException(string.Format("{0} must be between {1} and {2}.", key, minimum, maximum));
        }
        return value;
    }

    private static IPAddress ParseLoopback(string value)
    {
        IPAddress address;
        if (!IPAddress.TryParse(value, out address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || !IPAddress.IsLoopback(address))
        {
            throw new FormatException("ip must be an IPv4 address in 127.0.0.0/8.");
        }
        return address;
    }

    private static void ReadConfig(Dictionary<string, string> settings, string fileName)
    {
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
        if (!File.Exists(path))
        {
            return;
        }
        foreach (string rawLine in File.ReadLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }
            int separator = line.IndexOf('=');
            if (separator <= 0)
            {
                throw new FormatException(fileName + ": expected key=value: " + line);
            }
            settings[line.Substring(0, separator).Trim()] = line.Substring(separator + 1).Trim();
        }
    }
}
