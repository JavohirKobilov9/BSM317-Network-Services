using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal static class LoggerHost
{
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        try
        {
            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "ip", "127.0.0.9" },
                { "server_ip", "127.0.0.5" },
                { "server_port", "5514" }
            };
            ReadConfig(settings, "LoggerHost.conf");

            IPAddress localIp = ParseLoopback(settings["ip"], "ip");
            IPAddress serverIp = ParseLoopback(settings["server_ip"], "server_ip");
            int serverPort;
            if (!int.TryParse(settings["server_port"], NumberStyles.None, CultureInfo.InvariantCulture, out serverPort)
                || serverPort < 1 || serverPort > 65535)
            {
                throw new FormatException("server_port must be between 1 and 65535.");
            }

            var destination = new IPEndPoint(serverIp, serverPort);
            using (var socket = new UdpClient(new IPEndPoint(localIp, 0)))
            {
                RunConsole(socket, localIp, destination);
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
            Console.Error.WriteLine("Cannot start LoggerHost: " + error.Message);
        }
        return 1;
    }

    private static void RunConsole(UdpClient socket, IPAddress localIp, IPEndPoint destination)
    {
        string host = "LoggerHost (" + localIp + ")";
        Console.WriteLine("LoggerHost starting. IP={0}, LogServer={1}", localIp, destination);
        SendLog(socket, destination, host + " starting.");

        while (true)
        {
            Console.Write("> ");
            string line = Console.ReadLine();
            if (line == null)
            {
                break;
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            if (line.StartsWith("log ", StringComparison.OrdinalIgnoreCase))
            {
                string message = line.Substring(4).TrimStart();
                if (SendLog(socket, destination, "source=CONSOLE event=" + message))
                {
                    Console.WriteLine("Log sent.");
                }
                continue;
            }

            SendLog(socket, destination, "source=CONSOLE cmd=" + line);
            string command = line.ToLowerInvariant();
            if (command == "exit" || command == "quit")
            {
                break;
            }
            if (command == "show ip")
            {
                Console.WriteLine("IP: " + localIp);
            }
            else if (command == "echo" || command.StartsWith("echo ", StringComparison.Ordinal))
            {
                Console.WriteLine(line.Substring(4).TrimStart());
            }
            else
            {
                Console.WriteLine("Commands: show ip, echo <message>, log <message>, exit, quit");
            }
        }

        SendLog(socket, destination, host + " exiting.");
        Console.WriteLine("exiting...");
    }

    private static bool SendLog(UdpClient socket, IPEndPoint destination, string message)
    {
        byte[] datagram = Encoding.UTF8.GetBytes(message);
        try
        {
            socket.Send(datagram, datagram.Length, destination);
            return true;
        }
        catch (SocketException error)
        {
            Console.Error.WriteLine("UDP send failed: " + error.Message);
            return false;
        }
    }

    private static IPAddress ParseLoopback(string value, string setting)
    {
        IPAddress address;
        if (!IPAddress.TryParse(value, out address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || !IPAddress.IsLoopback(address))
        {
            throw new FormatException(setting + " must be an IPv4 address in 127.0.0.0/8.");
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
