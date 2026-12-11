using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AirMirror.Services;

/// <summary>
/// Result of a network measurement (round-trip latency, jitter, loss, link rate).
/// <see cref="LossPercent"/> is ICMP loss and is only meaningful when
/// <see cref="LossKnown"/> is true.
/// </summary>
public sealed record NetworkSample(
    string Peer,
    bool IsClient,
    double MinMs,
    double AvgMs,
    double MaxMs,
    double JitterMs,
    double LossPercent,
    double LinkMbps,
    bool Wireless,
    int ResponseCount,
    bool ViaTcp = false)
{
    /// <summary>True when at least one round trip was actually measured.</summary>
    public bool HasResponse => ResponseCount > 0;

    /// <summary>Loss is known only when the measurement used ICMP replies.</summary>
    public bool LossKnown => HasResponse && !ViaTcp;
}

/// <summary>
/// Measures the link between the PC and the iPhone: ICMP to the iPhone when an
/// AirPlay session is open (address read from the engine's TCP table), otherwise
/// to the default gateway. iOS often ignores ICMP, so a silent ICMP run falls back
/// to a TCP round trip: an answer (even a refusal) proves the host is reachable.
/// The link rate is read from Windows (<see cref="NetworkInterface.Speed"/>), with
/// no elevation and no location permission.
/// </summary>
public static class QualityProbe
{
    private const int PingCount = 8;
    private const int PingTimeoutMs = 600;
    private const int TcpTimeoutMs = 700;

    public static async Task<NetworkSample?> MeasureAsync(int controlPort, CancellationToken ct = default)
    {
        var target = ResolveTarget(controlPort);
        if (target is null)
        {
            return null;
        }

        var (address, isClient) = target.Value;
        var (linkMbps, wireless) = LinkInfo(address);

        var rtts = new List<double>();
        var lost = 0;
        var attempts = 0;
        var viaTcp = false;
        using var ping = new Ping();

        for (var i = 0; i < PingCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            attempts++;

            try
            {
                var reply = await ping.SendPingAsync(address, PingTimeoutMs).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    rtts.Add(reply.RoundtripTime);
                }
                else
                {
                    lost++;
                }
            }
            catch
            {
                lost++;
            }

            if (i < PingCount - 1)
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
            }

            // Three unanswered pings already mean "ICMP filtered": do not spend
            // the whole budget on it, the TCP fallback measures more usefully.
            if (rtts.Count == 0 && lost >= 3)
            {
                break;
            }
        }

        if (rtts.Count == 0)
        {
            // The host may simply filter ICMP: a TCP round trip still measures the
            // link, instead of reporting a 100 % loss that was never observed.
            if (await TcpRttAsync(address, isClient, ct).ConfigureAwait(false) is { } tcpRtt)
            {
                rtts.Add(tcpRtt);
                viaTcp = true;
            }
        }

        var jitter = 0.0;
        for (var i = 1; i < rtts.Count; i++)
        {
            jitter += Math.Abs(rtts[i] - rtts[i - 1]);
        }

        if (rtts.Count > 1)
        {
            jitter /= rtts.Count - 1;
        }

        return new NetworkSample(
            address.ToString(),
            isClient,
            rtts.Count > 0 ? rtts.Min() : 0,
            rtts.Count > 0 ? rtts.Average() : 0,
            rtts.Count > 0 ? rtts.Max() : 0,
            jitter,
            attempts > 0 ? lost * 100.0 / attempts : 0,
            linkMbps,
            wireless,
            rtts.Count,
            viaTcp);
    }

    /// <summary>
    /// Round trip to a TCP port. A successful connect and a "connection refused"
    /// both come from the host: either proves it is reachable and gives a real RTT.
    /// </summary>
    private static async Task<double?> TcpRttAsync(IPAddress address, bool isClient, CancellationToken ct)
    {
        int[] ports = isClient
            ? new[] { 7000, 47101, 47100 } // AirPlay server, then the receiver's control ports
            : new[] { 53, 80, 443 };       // typical router services

        foreach (var port in ports)
        {
            ct.ThrowIfCancellationRequested();

            var watch = Stopwatch.StartNew();
            using var client = new TcpClient(address.AddressFamily);
            try
            {
                var connect = client.ConnectAsync(address, port);
                var completed = await Task.WhenAny(connect, Task.Delay(TcpTimeoutMs, ct)).ConfigureAwait(false);

                if (completed == connect)
                {
                    await connect.ConfigureAwait(false);
                    watch.Stop();
                    return watch.Elapsed.TotalMilliseconds;
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                // The host answered with a reset: the round trip is genuine.
                watch.Stop();
                return watch.Elapsed.TotalMilliseconds;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Unreachable or blocked: try the next port.
            }
        }

        return null;
    }

    /// <summary>
    /// Measurement target: the connected iPhone (TCP connection to the engine's
    /// ports), otherwise the default gateway (representative of the local Wi-Fi).
    /// </summary>
    private static (IPAddress Address, bool IsClient)? ResolveTarget(int controlPort)
    {
        try
        {
            var peer = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpConnections()
                .Where(c => c.LocalEndPoint.AddressFamily == AddressFamily.InterNetwork)
                .Where(c => c.LocalEndPoint.Port >= controlPort && c.LocalEndPoint.Port <= controlPort + 2)
                .Select(c => c.RemoteEndPoint.Address)
                .FirstOrDefault(a => !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any));

            if (peer is not null)
            {
                return (peer, true);
            }
        }
        catch
        {
            // TCP table unavailable: measure the gateway instead.
        }

        var gateway = Gateway();
        return gateway is null ? null : (gateway, false);
    }

    private static IPAddress? Gateway()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var gateway in nic.GetIPProperties().GatewayAddresses)
                {
                    if (gateway.Address is { } address && address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return address;
                    }
                }
            }
        }
        catch
        {
            // No usable gateway.
        }

        return null;
    }

    /// <summary>Negotiated rate of the interface Windows routes to the measurement target.</summary>
    private static (double Mbps, bool Wireless) LinkInfo(IPAddress target)
    {
        try
        {
            // Connecting a UDP socket selects the local address without sending a datagram.
            using var route = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            route.Connect(new IPEndPoint(target, 9));
            if (route.LocalEndPoint is IPEndPoint local)
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus == OperationalStatus.Up &&
                        nic.GetIPProperties().UnicastAddresses.Any(entry => entry.Address.Equals(local.Address)))
                    {
                        return (Math.Max(0, nic.Speed) / 1_000_000.0,
                            nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or NetworkInformationException)
        {
            // Unknown rate: use latency and loss to recommend a profile.
        }

        return (0, false);
    }
}
