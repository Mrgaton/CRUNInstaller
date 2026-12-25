using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CRUNInstaller.HttpServer
{
    internal static partial class Api
    {
        private static readonly HttpClient web = new HttpClient(new HttpClientHandler()
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        })
        { Timeout = Timeout.InfiniteTimeSpan };

        private static void MapNetwork()
        {
            MapAsync("net/ping", async args =>
            {
                using var ping = new Ping();
                var replies = new List<object>();

                for (int i = 0; i < args.Number("count", 4); i++)
                {
                    var reply = await ping.SendPingAsync(args.Require("host"), args.Number("timeout", 1000));
                    replies.Add(new { status = reply.Status.ToString(), time = reply.RoundtripTime, address = reply.Address?.ToString() });
                }

                return replies;
            });

            MapAsync("net/resolve", async args => (await Dns.GetHostAddressesAsync(args.Require("host"))).Select(address => address.ToString()).ToArray());

            Map("net/adapters", args => NetworkInterface.GetAllNetworkInterfaces().Select(adapter =>
            {
                var properties = adapter.GetIPProperties();

                return new
                {
                    name = adapter.Name,
                    description = adapter.Description,
                    type = adapter.NetworkInterfaceType.ToString(),
                    status = adapter.OperationalStatus.ToString(),
                    mac = adapter.GetPhysicalAddress().ToString(),
                    speed = adapter.Speed,
                    addresses = properties.UnicastAddresses.Select(item => item.Address.ToString()).ToArray(),
                    gateways = properties.GatewayAddresses.Select(item => item.Address.ToString()).ToArray(),
                    dns = properties.DnsAddresses.Select(item => item.ToString()).ToArray(),
                };
            }).ToArray());

            Map("net/connections", args =>
            {
                var properties = IPGlobalProperties.GetIPGlobalProperties();

                return new
                {
                    tcp = properties.GetActiveTcpConnections().Select(item => new { local = item.LocalEndPoint.ToString(), remote = item.RemoteEndPoint.ToString(), state = item.State.ToString() }).ToArray(),
                    tcpListeners = properties.GetActiveTcpListeners().Select(item => item.ToString()).ToArray(),
                    udpListeners = properties.GetActiveUdpListeners().Select(item => item.ToString()).ToArray(),
                };
            });

            MapAsync("net/http", async args =>
            {
                using var request = new HttpRequestMessage(new HttpMethod(args.Text("method", "GET")), args.Require("url"));
                using var cancellation = new CancellationTokenSource(args.Number("timeout", 100000));

                if (args.Has("body"))
                    request.Content = new ByteArrayContent(args.Flag("base64") ? Convert.FromBase64String(args.Text("body")) : Encoding.UTF8.GetBytes(args.Text("body")));

                foreach (var header in args.Pairs("headers"))
                {
                    if (request.Headers.TryAddWithoutValidation(header.Key, header.Value)) continue;

                    request.Content ??= new ByteArrayContent([]);
                    request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                using var response = await web.SendAsync(request, cancellation.Token);
                byte[] body = await response.Content.ReadAsByteArrayAsync();

                return new
                {
                    status = (int)response.StatusCode,
                    statusText = response.ReasonPhrase,
                    url = response.RequestMessage.RequestUri.ToString(),
                    headers = response.Headers.Concat(response.Content.Headers).ToDictionary(header => header.Key.ToLowerInvariant(), header => string.Join(", ", header.Value)),
                    body = Convert.ToBase64String(body),
                };
            });
        }
    }
}
