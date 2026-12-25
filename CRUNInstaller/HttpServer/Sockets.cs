using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CRUNInstaller.HttpServer
{
    internal static class Sockets
    {
        private const int maxMessageBytes = 16 * 1024 * 1024;

        private static readonly ConcurrentDictionary<Channel, byte> channels = new ConcurrentDictionary<Channel, byte>();

        public static int Count => channels.Count;

        public static void CloseAll()
        {
            foreach (var channel in channels.Keys) channel.Release();
        }

        public static async Task Handle(HttpListenerContext context)
        {
            try
            {
                var request = context.Request;
                string[] protocols = (request.Headers["Sec-WebSocket-Protocol"] ?? string.Empty).Split(',').Select(item => item.Trim()).ToArray();

                if (!request.IsLocal || protocols.Length != 2 || protocols[0] != "crun" || !string.Equals(protocols[1], Server.token, StringComparison.Ordinal))
                {
                    context.Response.StatusCode = 401;
                    context.Response.Close();
                    return;
                }

                var socket = (await context.AcceptWebSocketAsync("crun")).WebSocket;

                using (socket)
                {
                    var channel = new Channel(socket);
                    channels.TryAdd(channel, 0);

                    try
                    {
                        var first = await channel.Receive();
                        if (first == null) return;

                        var args = Arguments.Parse(Encoding.UTF8.GetString(first));

                        switch (request.Url.LocalPath.ToLowerInvariant())
                        {
                            case "/ws/process": await RunProcess(channel, args); break;
                            case "/ws/tcp": await ConnectTcp(channel, args); break;
                            case "/ws/udp": await OpenUdp(channel, args); break;
                            case "/ws/listen": await ListenTcp(channel, args); break;
                            case "/ws/watch": await Watch(channel, args); break;
                            default: throw new ArgumentException("Unknown channel.");
                        }
                    }
                    catch (WebSocketException) { }
                    catch (Exception ex)
                    {
                        await channel.Send(new { type = "error", message = ex.Message });
                    }
                    finally
                    {
                        channel.Release();
                        channels.TryRemove(channel, out _);
                        await channel.Close();
                    }
                }
            }
            catch (HttpListenerException) { }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
        }

        private static async Task RunProcess(Channel channel, Arguments args)
        {
            var info = new ProcessStartInfo
            {
                FileName = args.FilePath("path"),
                Arguments = string.Join(" ", args.List("args").Select(Helper.QuoteArgument)),
                WorkingDirectory = args.Has("cwd") ? args.FilePath("cwd") : Directory.GetCurrentDirectory(),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Helper.ConsoleEncoding,
                StandardErrorEncoding = Helper.ConsoleEncoding,
            };

            if (args.Has("commandLine")) info.Arguments = args.Text("commandLine");

            foreach (var pair in args.Pairs("env")) info.EnvironmentVariables[pair.Key] = pair.Value;

            using var process = Process.Start(info);

            channel.OnRelease(() =>
            {
                try { if (!process.HasExited) Api.KillTree(process); }
                catch (InvalidOperationException) { }
            });

            await channel.Send(new { type = "open", pid = process.Id });

            var output = Pump(channel, process.StandardOutput, "stdout");
            var error = Pump(channel, process.StandardError, "stderr");

            var stdin = new StreamWriter(process.StandardInput.BaseStream, Helper.ConsoleEncoding) { AutoFlush = true };

            var input = Task.Run(async () =>
            {
                byte[] message;

                while ((message = await channel.Receive()) != null)
                {
                    var command = Arguments.Parse(Encoding.UTF8.GetString(message));

                    try
                    {
                        switch (command.Require("type"))
                        {
                            case "stdin": await stdin.WriteAsync(command.Require("data")); break;
                            case "end": stdin.Close(); break;
                            case "kill": Api.KillTree(process); break;
                        }
                    }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                }
            });

            var exited = Task.Run(() => process.WaitForExit());

            if (await Task.WhenAny(exited, input) == exited)
            {
                await Task.WhenAny(Task.WhenAll(output, error), Task.Delay(2000));
                await channel.Send(new { type = "exit", code = process.ExitCode });
            }

            channel.Release();
        }

        private static async Task Pump(Channel channel, StreamReader reader, string type)
        {
            var buffer = new char[8192];
            int count;

            try
            {
                while ((count = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    await channel.Send(new { type, data = new string(buffer, 0, count) });
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
        }

        private static async Task ConnectTcp(Channel channel, Arguments args)
        {
            string host = args.Require("host");

            using var client = new TcpClient();
            channel.OnRelease(client.Close);

            await client.ConnectAsync(host, args.Number("port"));

            Stream stream = client.GetStream();

            if (args.Flag("tls"))
            {
                var secure = args.Flag("verify", true)
                    ? new SslStream(stream)
                    : new SslStream(stream, false, (sender, certificate, chain, errors) => true);

                await secure.AuthenticateAsClientAsync(args.Text("serverName", host), null, SslProtocols.None, false);
                stream = secure;
            }

            await channel.Send(new { type = "open" });

            var reading = Task.Run(async () =>
            {
                var buffer = new byte[65536];
                int count;

                while ((count = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    await channel.SendBytes(buffer, count);
            });

            var writing = Task.Run(async () =>
            {
                byte[] message;

                while ((message = await channel.Receive()) != null)
                    await stream.WriteAsync(message, 0, message.Length);
            });

            if (await Task.WhenAny(reading, writing) == reading)
            {
                await reading;
                await channel.Send(new { type = "close" });
            }
            else await writing;
        }

        private static async Task OpenUdp(Channel channel, Arguments args)
        {
            using var client = new UdpClient(new IPEndPoint(IPAddress.Any, args.Number("port")));
            channel.OnRelease(client.Close);

            client.EnableBroadcast = args.Flag("broadcast");

            await channel.Send(new { type = "open", port = ((IPEndPoint)client.Client.LocalEndPoint).Port });

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        var packet = await client.ReceiveAsync();

                        await channel.Send(new { type = "message", host = packet.RemoteEndPoint.Address.ToString(), port = packet.RemoteEndPoint.Port, data = Convert.ToBase64String(packet.Buffer) });
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (WebSocketException) { break; }
                }
            });

            byte[] message;

            while ((message = await channel.Receive()) != null)
            {
                var command = Arguments.Parse(Encoding.UTF8.GetString(message));
                byte[] data = Convert.FromBase64String(command.Require("data"));

                await client.SendAsync(data, data.Length, command.Require("host"), command.Number("port"));
            }
        }

        private static async Task ListenTcp(Channel channel, Arguments args)
        {
            var listener = new TcpListener(IPAddress.Parse(args.Text("host", "127.0.0.1")), args.Number("port"));
            var clients = new ConcurrentDictionary<int, TcpClient>();
            int lastId = 0;

            listener.Start();
            channel.OnRelease(() =>
            {
                listener.Stop();
                foreach (var client in clients.Values) client.Close();
            });

            await channel.Send(new { type = "open", port = ((IPEndPoint)listener.LocalEndpoint).Port });

            async Task Serve(int id, TcpClient client)
            {
                var endpoint = (IPEndPoint)client.Client.RemoteEndPoint;
                await channel.Send(new { type = "connection", id, host = endpoint.Address.ToString(), port = endpoint.Port });

                var buffer = new byte[65536];
                int count;

                try
                {
                    while ((count = await client.GetStream().ReadAsync(buffer, 0, buffer.Length)) > 0)
                        await channel.Send(new { type = "data", id, data = Convert.ToBase64String(buffer, 0, count) });
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }

                if (clients.TryRemove(id, out _)) client.Close();
                await channel.Send(new { type = "disconnect", id });
            }

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;

                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (InvalidOperationException) { break; }

                    int id = Interlocked.Increment(ref lastId);
                    clients[id] = client;
                    _ = Task.Run(() => Serve(id, client));
                }
            });

            byte[] message;

            while ((message = await channel.Receive()) != null)
            {
                var command = Arguments.Parse(Encoding.UTF8.GetString(message));
                if (!clients.TryGetValue(command.Number("id"), out var client)) continue;

                if (command.Require("type") == "disconnect") client.Close();
                else
                {
                    byte[] data = Convert.FromBase64String(command.Require("data"));

                    try { await client.GetStream().WriteAsync(data, 0, data.Length); }
                    catch (IOException) { }
                    catch (InvalidOperationException) { }
                }
            }
        }

        private static async Task Watch(Channel channel, Arguments args)
        {
            using var watcher = new FileSystemWatcher(args.FilePath("path"), args.Text("filter", "*"))
            {
                IncludeSubdirectories = args.Flag("recursive"),
                InternalBufferSize = 65536,
            };

            void Report(string type, string path, string oldPath = null) => _ = channel.TrySend(new { type, path, oldPath });

            watcher.Created += (_, e) => Report("created", e.FullPath);
            watcher.Changed += (_, e) => Report("changed", e.FullPath);
            watcher.Deleted += (_, e) => Report("deleted", e.FullPath);
            watcher.Renamed += (_, e) => Report("renamed", e.FullPath, e.OldFullPath);
            watcher.Error += (_, e) => Report("overflow", watcher.Path);
            watcher.EnableRaisingEvents = true;

            await channel.Send(new { type = "open" });

            while (await channel.Receive() != null) { }
        }

        private sealed class Channel
        {
            private readonly WebSocket socket;
            private readonly SemaphoreSlim sending = new SemaphoreSlim(1);
            private Action release;

            public Channel(WebSocket socket) => this.socket = socket;

            public void OnRelease(Action action) => release = action;

            public void Release() => Interlocked.Exchange(ref release, null)?.Invoke();

            public Task Send(object message)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(Api.ToJson(message));
                return Write(bytes, bytes.Length, WebSocketMessageType.Text);
            }

            public async Task TrySend(object message)
            {
                try { await Send(message); }
                catch (WebSocketException) { }
                catch (ObjectDisposedException) { }
            }

            public Task SendBytes(byte[] bytes, int count) => Write(bytes, count, WebSocketMessageType.Binary);

            private async Task Write(byte[] bytes, int count, WebSocketMessageType type)
            {
                await sending.WaitAsync();

                try
                {
                    if (socket.State == WebSocketState.Open)
                        await socket.SendAsync(new ArraySegment<byte>(bytes, 0, count), type, true, CancellationToken.None);
                }
                finally { sending.Release(); }
            }

            public async Task<byte[]> Receive()
            {
                var buffer = new byte[65536];

                using var message = new MemoryStream();

                while (socket.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult result;

                    try { result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None); }
                    catch (WebSocketException) { return null; }
                    catch (ObjectDisposedException) { return null; }
                    catch (HttpListenerException) { return null; }

                    if (result.MessageType == WebSocketMessageType.Close) return null;

                    if (message.Length + result.Count > maxMessageBytes) return null;

                    message.Write(buffer, 0, result.Count);

                    if (result.EndOfMessage) return message.ToArray();
                }

                return null;
            }

            public async Task Close()
            {
                await sending.WaitAsync();

                try
                {
                    if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                }
                catch (WebSocketException) { }
                catch (HttpListenerException) { }
                finally { sending.Release(); }
            }
        }
    }
}
