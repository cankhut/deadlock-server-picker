using CommunityToolkit.Mvvm.ComponentModel;
using ServerPickerX.Services.Pings;
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace ServerPickerX.Models
{
    // ObservableObject base class requires a partial class type to  
    // generate boiler plate code for common MVVM implementations
    public partial class ServerModel : ObservableObject
    {
        // State token rendered as a coloured dot, not display text
        public const string StatusUp = "up";

        public const string StatusDown = "down";

        // Placeholder shown while a probe is in flight
        public const string PendingReading = "\u2026";

        public string Flag { get; set; } = "";

        public string Name { get; set; } = "";

        public string Description { get; set; } = "";

        [ObservableProperty]
        public string? ping;

        [ObservableProperty]
        public string? status;
         
        [ObservableProperty]
        public string? packetLoss;

        // True while a firewall rule exists for this server
        [ObservableProperty]
        public bool isBlocked;

        public List<RelayModel> RelayModels { get; set; } = [];

        // On Linux only this many servers are pinged at once. A sweep that pings every
        // server together sends hundreds of requests in a burst, and networks behind
        // carrier grade NAT start refusing them (see IcmpSocketPingService). Windows
        // pings as it always has, so its refresh is no slower
        public const int MaxConcurrentServerPingsOnLinux = 8;

        private static readonly SemaphoreSlim? LinuxPingLimiter =
            OperatingSystem.IsLinux() ? new SemaphoreSlim(MaxConcurrentServerPingsOnLinux) : null;

        // Used when no ping service is handed in, as in the tests
        private static readonly IPingService SystemPing = new SystemPingService();

        private CancellationTokenSource? _cancelTokenSource;

        // The reading the card showed before the ping now running started. A ping that
        // replaces one still running takes this over: the pending mark that one left on
        // the card is not a reading, and keeping it would lose a blocked server's last ping
        private string? _pingBefore;
        private string? _packetLossBefore;
        private string? _statusBefore;

        public async void PingServer(IPingService? pingService = null) => await PingServerAsync(pingService);

        public async Task PingServerAsync(IPingService? pingService = null)
        {
            pingService ??= SystemPing;

            if (this._cancelTokenSource != null)
            {
                this._cancelTokenSource.Cancel();
            }

            this._cancelTokenSource = new CancellationTokenSource();
            var cancelToken = this._cancelTokenSource.Token;

            // A blocked server drops every probe, so the reading taken before it was
            // blocked is restored rather than replaced with a row of timeouts
            if (Ping != PendingReading)
            {
                _pingBefore = Ping;
                _packetLossBefore = PacketLoss;
                _statusBefore = Status;
            }

            Ping = PendingReading;

            if (LinuxPingLimiter != null)
            {
                try
                {
                    await LinuxPingLimiter.WaitAsync(cancelToken);
                }
                catch (OperationCanceledException)
                {
                    // A newer ping of this server replaced this one while it waited its turn
                    return;
                }
            }

            try
            {
                await PingRelaysAsync(pingService, cancelToken);
            }
            finally
            {
                LinuxPingLimiter?.Release();
            }
        }

        private async Task PingRelaysAsync(IPingService pingService, CancellationToken cancelToken)
        {
            RelayModel? bestRelay = null;
            long bestRtt = long.MaxValue;

            // Phase 1, Find the best relay (lowest RTT)
            foreach (RelayModel relay in RelayModels)
            {
                try
                {
                    long? rtt = await pingService.SendPingAsync(
                        IPAddress.Parse(relay.IPv4),
                        TimeSpan.FromMilliseconds(800),
                        cancelToken
                        );

                    if (rtt != null && rtt.Value < bestRtt)
                    {
                        bestRtt = rtt.Value;
                        bestRelay = relay;
                    }
                }
                catch (OperationCanceledException) { }
            }

            // A newer ping of this server cancelled this one, so the results are its to
            // write. Carrying on would count the cancelled probes as lost and could put
            // this old reading on the card after the newer one
            if (cancelToken.IsCancellationRequested)
            {
                return;
            }

            if (bestRelay != null)
            {
                PacketLoss = PendingReading;

                // Phase 2, Probe the best relay 4 times
                int successCount = 0;
                long totalRtt = 0;
                const int probeCount = 4;

                for (int i = 0; i < probeCount; i++)
                {
                    try
                    {
                        long? rtt = await pingService.SendPingAsync(
                            IPAddress.Parse(bestRelay.IPv4),
                            TimeSpan.FromMilliseconds(2000),
                            cancelToken
                            );

                        if (rtt != null)
                        {
                            successCount++;
                            totalRtt += rtt.Value;
                        }
                    }
                    catch (OperationCanceledException) { }
                }

                if (cancelToken.IsCancellationRequested)
                {
                    return;
                }

                if (successCount > 0)
                {
                    // Mean of the successful probes. The lowest of the four hides a
                    // relay that answers fast most of the time and stalls occasionally
                    long averageRtt = (long)Math.Round((double)totalRtt / successCount);

                    // Cast before dividing, integer division here only yields 0 or 1
                    double lossPercent = (1 - ((double)successCount / probeCount)) * 100;

                    Ping = averageRtt + "ms";
                    PacketLoss = $"{lossPercent:F0}%";
                    Status = StatusUp;
                }
                else
                {
                    RestoreReading(_pingBefore, _packetLossBefore, _statusBefore);
                }
            }
            else if (Ping == PendingReading)
            {
                RestoreReading(_pingBefore, _packetLossBefore, _statusBefore);
            }
        }

        // Applies a reading recovered from settings so a blocked server still has a
        // ping to sort by after a restart, when no probe of it can succeed
        public void ApplyStoredReading(string? storedPing, string? storedPacketLoss)
        {
            if (string.IsNullOrWhiteSpace(storedPing))
            {
                return;
            }

            Ping = storedPing;
            PacketLoss = storedPacketLoss;
            Status = StatusUp;
        }

        private void RestoreReading(string? previousPing, string? previousPacketLoss, string? previousStatus)
        {
            bool hasPreviousReading = !string.IsNullOrWhiteSpace(previousPing)
                && previousPing != PendingReading;

            if (IsBlocked && hasPreviousReading)
            {
                Ping = previousPing;
                PacketLoss = previousPacketLoss;
                Status = previousStatus;

                return;
            }

            Ping = "";
            PacketLoss = "";
            Status = StatusDown;
        }
    }
}
