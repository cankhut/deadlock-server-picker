using ServerPickerX.Services.SystemFirewalls;

namespace ServerPickerX.Tests.Services.SystemFirewalls
{
    // The helper is the part that runs as root on Linux, so what it agrees to run is the
    // whole of what the password window hands over. Every command the firewall service
    // builds has to get through, and nothing else may
    public class IptablesHelperTests
    {
        private static string[] Split(string command) => command.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        [Fact]
        public void RunsEveryCommandTheFirewallServiceBuilds()
        {
            string[] addresses = ["155.133.226.68", "155.133.226.69"];

            Assert.True(IptablesHelper.IsAllowed(Split(LinuxFirewallService.ListCommand())));
            Assert.True(IptablesHelper.IsAllowed(Split(LinuxFirewallService.ListCommand(inbound: true))));
            Assert.True(IptablesHelper.IsAllowed(Split(LinuxFirewallService.BlockCommand(addresses))));
            Assert.True(IptablesHelper.IsAllowed(Split(LinuxFirewallService.UnblockCommand(addresses))));
            Assert.True(IptablesHelper.IsAllowed(Split(LinuxFirewallService.UnblockCommand(addresses, olderInboundRule: true))));
            Assert.True(IptablesHelper.IsAllowed(Split(LinuxFirewallService.BlockCommand(["155.133.226.68"]))));
        }

        [Theory]
        // Wipes every rule, the one thing this app must never do
        [InlineData("-F")]
        [InlineData("-w 5 -F OUTPUT")]
        // Runs any program as root through iptables' module loading
        [InlineData("--modprobe=/tmp/x -w 5 -S OUTPUT")]
        [InlineData("-w 5 -S OUTPUT --modprobe=/tmp/x")]
        // Appended, on another chain, without the comment, another target
        [InlineData("-w 5 -A OUTPUT -d 1.2.3.4 -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I FORWARD -d 1.2.3.4 -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d 1.2.3.4 -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d 1.2.3.4 -m comment --comment someone_else -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d 1.2.3.4 -m comment --comment server_picker_x -j ACCEPT")]
        [InlineData("-w 5 -I INPUT -s 1.2.3.4 -j DROP")]
        // Addresses the app never sends: ranges, names, short forms, IPv6, options
        [InlineData("-w 5 -I OUTPUT -d 1.2.3.0/24 -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d example.com -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d 1.2.3 -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d 01.2.3.4 -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d ::1 -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d 1.2.3.4,,5.6.7.8 -m comment --comment server_picker_x -j DROP")]
        [InlineData("-w 5 -I OUTPUT -d -j -m comment --comment server_picker_x -j DROP")]
        // One token more or less
        [InlineData("-w 5 -S")]
        [InlineData("-w 5 -S OUTPUT -v")]
        public void RefusesAnythingElse(string command)
        {
            Assert.False(IptablesHelper.IsAllowed(Split(command)));
        }

        [Fact]
        public void RefusesNothingAtAll()
        {
            Assert.False(IptablesHelper.IsAllowed([]));
            Assert.False(IptablesHelper.IsAllowed([""]));
        }

        [Fact]
        public void ARequestComesThroughTheLineAsSent()
        {
            string[] arguments = Split(LinuxFirewallService.BlockCommand(["155.133.226.68", "155.133.226.69"]));

            string line = IptablesHelper.EncodeRequest(arguments);

            Assert.DoesNotContain("\n", line);
            Assert.Equal(arguments, IptablesHelper.DecodeRequest(line));
        }

        [Theory]
        [InlineData("has\ttab")]
        [InlineData("has\nbreak")]
        [InlineData("")]
        public void ARequestThatCouldBreakTheLineIsNotSent(string argument)
        {
            Assert.Throws<ArgumentException>(() => IptablesHelper.EncodeRequest(["-w", "5", argument]));
        }

        // A rule listing is several lines, so it travels encoded and comes back exactly
        [Fact]
        public void AnAnswerComesBackAsPrinted()
        {
            const string listing = "-P OUTPUT ACCEPT\n-A OUTPUT -d 155.133.226.68/32 -m comment --comment server_picker_x -j DROP\n";

            string line = IptablesHelper.EncodeResponse(1, listing, "iptables: Bad rule.\n");

            Assert.True(IptablesHelper.TryDecodeResponse(line, out int exitCode, out string output, out string error));
            Assert.Equal(1, exitCode);
            Assert.Equal(listing, output);
            Assert.Equal("iptables: Bad rule.\n", error);
        }

        [Theory]
        [InlineData("")]
        [InlineData("ready")]
        [InlineData("0\tnot base64!\t")]
        [InlineData("zero\t\t")]
        public void AGarbledAnswerIsNotTakenForOne(string line)
        {
            Assert.False(IptablesHelper.TryDecodeResponse(line, out _, out _, out _));
        }

        // Started without root it says so and stops, before reading a single command
        [Fact]
        public void WithoutRootTheHelperRunsNothing()
        {
            if (OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess)
            {
                return;
            }

            using StringReader input = new("-w 5 -S OUTPUT\n");
            using StringWriter output = new();

            int exitCode = IptablesHelper.Run(input, output);

            Assert.Equal(1, exitCode);
            Assert.StartsWith(IptablesHelper.FailedPrefix, output.ToString());
            Assert.Equal("-w 5 -S OUTPUT", input.ReadLine());
        }
    }
}
