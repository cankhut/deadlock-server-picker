using Moq;
using ServerPickerX.Factories.Models;
using ServerPickerX.Models;
using ServerPickerX.Services.Pings;
using ServerPickerX.Tests.Attributes;
using System.Net;

namespace ServerPickerX.Tests.Models
{
    public class ServerModelTests
    {
        // Answers every ping after the given time
        private static Mock<IPingService> Answering(long milliseconds)
        {
            Mock<IPingService> pingService = new();

            pingService
                .Setup(i => i.SendPingAsync(It.IsAny<IPAddress>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(milliseconds);

            return pingService;
        }

        // Answers the first ping, then waits on every later one until it is cancelled,
        // the way a ping that a newer one replaces is cut off halfway through
        private static Mock<IPingService> AnsweringOnceThenStalling()
        {
            int calls = 0;
            Mock<IPingService> pingService = new();

            pingService
                .Setup(i => i.SendPingAsync(It.IsAny<IPAddress>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns(async (IPAddress address, TimeSpan timeout, CancellationToken cancellationToken) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        return (long?)30;
                    }

                    await Task.Delay(Timeout.Infinite, cancellationToken);

                    return null;
                });

            return pingService;
        }

        // The replaced ping used to carry on, count its cancelled probes as lost and
        // write that over the newer reading, so a card could show the wrong ping and loss
        [Fact]
        public async Task APingANewerOneReplaced_LeavesTheResultToIt()
        {
            ServerModel serverModel = ServerModelFactory.Create(1)[0];

            Task replaced = serverModel.PingServerAsync(AnsweringOnceThenStalling().Object);

            await serverModel.PingServerAsync(Answering(20).Object);
            await replaced;

            Assert.Equal("20ms", serverModel.Ping);
            Assert.Equal("0%", serverModel.PacketLoss);
            Assert.Equal(ServerModel.StatusUp, serverModel.Status);
        }

        // A blocked server answers no probe. When a ping of it is replaced halfway, the
        // newer one still puts back the reading taken before the block, not the pending mark
        [Fact]
        public async Task AReplacedPingOfABlockedServer_KeepsItsLastReading()
        {
            ServerModel serverModel = ServerModelFactory.Create(1)[0];

            await serverModel.PingServerAsync(Answering(42).Object);

            serverModel.IsBlocked = true;

            Mock<IPingService> stalling = new();
            stalling
                .Setup(i => i.SendPingAsync(It.IsAny<IPAddress>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns(async (IPAddress address, TimeSpan timeout, CancellationToken cancellationToken) =>
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);

                    return (long?)null;
                });

            Mock<IPingService> unanswered = new();
            unanswered
                .Setup(i => i.SendPingAsync(It.IsAny<IPAddress>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long?)null);

            Task replaced = serverModel.PingServerAsync(stalling.Object);

            await serverModel.PingServerAsync(unanswered.Object);
            await replaced;

            Assert.Equal("42ms", serverModel.Ping);
            Assert.Equal(ServerModel.StatusUp, serverModel.Status);
        }

        [LinuxFact]
        public async Task OnLinux_OnlyAFewServersArePingedAtOnce()
        {
            int inFlight = 0;
            int mostAtOnce = 0;
            object counterLock = new();

            // A server pings its relays one after another, so the pings in flight are
            // the servers being pinged
            Mock<IPingService> pingService = new();
            pingService
                .Setup(i => i.SendPingAsync(It.IsAny<IPAddress>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    lock (counterLock)
                    {
                        inFlight++;
                        mostAtOnce = Math.Max(mostAtOnce, inFlight);
                    }

                    await Task.Delay(20);

                    lock (counterLock)
                    {
                        inFlight--;
                    }

                    return (long?)1;
                });

            List<ServerModel> serverModels = ServerModelFactory.Create(ServerModel.MaxConcurrentServerPingsOnLinux * 3);

            await Task.WhenAll(serverModels.Select(serverModel => serverModel.PingServerAsync(pingService.Object)));

            Assert.InRange(mostAtOnce, 1, ServerModel.MaxConcurrentServerPingsOnLinux);
            Assert.All(serverModels, serverModel => Assert.Equal("1ms", serverModel.Ping));
        }
    }
}
