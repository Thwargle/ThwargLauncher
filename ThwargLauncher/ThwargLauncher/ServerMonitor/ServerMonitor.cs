using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AddressParser = ThwargUtils.AddressParser;
using PacketFlags = ThwargLauncher.Packet.PacketHeaderFlags;

namespace ThwargLauncher
{
    internal class ServerMonitor
    {
        public delegate IEnumerable<ServerModel> GetServerAction();
        private CancellationTokenSource _stop;
        private Task _polling;
        private readonly Dictionary<Guid, DateTime> _lastCheck = new Dictionary<Guid, DateTime>();

        // Called on the WPF dispatcher. Snapshot the collection and update models
        // here, with just the network work running off the dispatcher.
        public void StartMonitor(GetServerAction fetchServers)
        {
            if (!Properties.Settings.Default.CheckServerStatus || _polling != null) return;
            _stop = new CancellationTokenSource();
            _polling = MonitorLoop(fetchServers, _stop.Token);
        }

        public async Task StopMonitor()
        {
            if (_polling == null) return;
            _stop.Cancel();
            try { await _polling; }
            catch (OperationCanceledException) { }
            finally
            {
                _stop.Dispose();
                _polling = null;
            }
        }

        private async Task MonitorLoop(GetServerAction fetchServers, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var servers = fetchServers().ToArray();
                    await Task.WhenAll(servers.Select(s => CheckServer(s, stop)));
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    Logger.WriteError("Server monitor: {0}", ex.Message);
                }
                await Task.Delay(TimeSpan.FromSeconds(15), stop);
            }
        }

        private async Task CheckServer(ServerModel server, CancellationToken stop)
        {
            string address = server.ServerIpAndPort;
            bool up = false;
            try
            {
                DateTime last;
                int delay = server.UpStatus == ServerModel.ServerUpStatusEnum.Up
                    ? server.StatusOnlineIntervalSeconds : server.StatusOfflineIntervalSeconds;
                if (_lastCheck.TryGetValue(server.ServerId, out last) && (DateTime.UtcNow - last).TotalSeconds < delay)
                    return;
                _lastCheck[server.ServerId] = DateTime.UtcNow;
                var endpoint = AddressParser.Parse(address);
                if (!string.IsNullOrWhiteSpace(endpoint.Ip) && endpoint.Port > 0 && endpoint.Port <= 65535)
                    up = await Task.Run(() => Probe(endpoint.Ip, endpoint.Port, stop), stop);
            }
            catch (Exception ex)
            {
                if (!stop.IsCancellationRequested) Logger.WriteDebug("Server check failed: {0}", ex.Message);
            }
            if (stop.IsCancellationRequested || server.ServerIpAndPort != address) return;
            server.UpStatus = up ? ServerModel.ServerUpStatusEnum.Up : ServerModel.ServerUpStatusEnum.Down;
            server.ConnectionStatus = up ? "✓" : "X";
        }

        private static async Task<bool> Probe(string host, int port, CancellationToken stop)
        {
            using (var client = new UdpClient())
            {
                client.Connect(host, port);
                stop.ThrowIfCancellationRequested();
                byte[] request = Packet.MakeLoginPacket();
                client.Send(request, request.Length);
                // A game message can arrive before the connect header. Keep one
                // deadline for the whole probe, even if more datagrams arrive.
                var timeout = Task.Delay(3000, stop);
                while (!timeout.IsCompleted)
                {
                    var receive = client.ReceiveAsync();
                    if (await Task.WhenAny(receive, timeout) != receive)
                    {
                        client.Close();
                        try { await receive; }
                        catch (ObjectDisposedException) { }
                        catch (SocketException) { }
                        break;
                    }
                    if (IsServerReply((await receive).Buffer)) return true;
                }
                return false;
            }
        }

        internal static bool IsServerReply(byte[] data)
        {
            const int headerSize = 20;
            if (data == null || data.Length < headerSize) return false;
            int size = BitConverter.ToUInt16(data, 16);
            if (headerSize + size != data.Length) return false;

            // GDLE rejects the tracker login with an eight-byte NetError.
            // That confirms reachability just as ACE's connect request does.
            var flags = (PacketFlags)BitConverter.ToUInt32(data, 4);
            int required = 0;
            if ((flags & PacketFlags.ConnectRequest) != 0) required += 32;
            if ((flags & PacketFlags.NetError) != 0) required += 8;
            if ((flags & PacketFlags.NetErrorDisconnect) != 0) required += 8;
            if ((flags & PacketFlags.ServerStatus) != 0) required += 4;
            return required > 0 && size >= required;
        }
    }
}
