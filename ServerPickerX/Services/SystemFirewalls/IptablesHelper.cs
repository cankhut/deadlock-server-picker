using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ServerPickerX.Services.SystemFirewalls
{
    // The only part of the app that runs as root on Linux. LinuxIptablesRunner starts the
    // app's own executable with Argument once per session, through the desktop's own
    // password window, and it stays until the app closes: when the app goes, its end of
    // the pipe closes and Run returns. It opens no window, reads and writes no file and
    // runs nothing but iptables, and only the exact commands LinuxFirewallService builds
    // (see IsAllowed). Anything else is refused, so even another program that managed to
    // write into the pipe could do no more than add or remove the app's own DROP rules
    public static class IptablesHelper
    {
        public const string Argument = "--iptables-helper";

        // The first line the helper writes, once it is ready for commands
        public const string ReadyLine = "ready";

        // Written instead of ReadyLine when it cannot work at all, followed by the reason
        public const string FailedPrefix = "failed\t";

        // The exit code a refused command gets, one iptables itself never uses
        public const int RefusedExitCode = 250;

        // Far more than any server has, Valve's servers have a handful of addresses each
        private const int MaxAddressesPerCommand = 256;

        private static readonly TimeSpan IptablesTimeout = TimeSpan.FromSeconds(30);

        // The commands the helper runs, token for token, as LinuxFirewallService builds them.
        // A null is a comma separated list of addresses. IptablesHelperTests checks that
        // every command the service builds is on this list
        private static readonly string?[][] AllowedCommands =
        [
            ["-w", "5", "-S", "OUTPUT"],
            ["-w", "5", "-S", "INPUT"],
            ["-w", "5", "-I", "OUTPUT", "-d", null, "-m", "comment", "--comment", LinuxFirewallService.RuleComment, "-j", "DROP"],
            ["-w", "5", "-D", "OUTPUT", "-d", null, "-m", "comment", "--comment", LinuxFirewallService.RuleComment, "-j", "DROP"],
            ["-w", "5", "-D", "INPUT", "-s", null, "-j", "DROP"],
        ];

        // Looked up at fixed places, never through PATH
        private static readonly string[] IptablesLocations =
            ["/usr/sbin/iptables", "/sbin/iptables", "/usr/bin/iptables", "/bin/iptables"];

        public static int Run() => Run(Console.In, Console.Out);

        public static int Run(TextReader input, TextWriter output)
        {
            if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess)
            {
                output.WriteLine(FailedPrefix + Encode("the firewall helper only runs as root on Linux"));
                output.Flush();

                return 1;
            }

            string? iptables = FindIptables();

            if (iptables == null)
            {
                output.WriteLine(FailedPrefix + Encode("iptables is not installed"));
                output.Flush();

                return 1;
            }

            output.WriteLine(ReadyLine);
            output.Flush();

            string? line;

            while ((line = input.ReadLine()) != null)
            {
                string[] arguments = DecodeRequest(line);

                (int exitCode, string stdOut, string stdErr) = IsAllowed(arguments)
                    ? RunIptables(iptables, arguments)
                    : (RefusedExitCode, "", "refused, this is not a command the app sends");

                output.WriteLine(EncodeResponse(exitCode, stdOut, stdErr));
                output.Flush();
            }

            return 0;
        }

        public static string? FindIptables() => IptablesLocations.FirstOrDefault(File.Exists);

        public static bool IsAllowed(IReadOnlyList<string> arguments)
            => AllowedCommands.Any(command => Matches(command, arguments));

        // "155.133.226.68,155.133.226.70": IPv4 addresses written the usual way and nothing
        // else, so a leading dash, a range or a host name never gets through
        public static bool IsAddressList(string value)
        {
            string[] addresses = value.Split(',');

            if (addresses.Length > MaxAddressesPerCommand)
            {
                return false;
            }

            foreach (string address in addresses)
            {
                if (!IPAddress.TryParse(address, out IPAddress? parsed)
                    || parsed.AddressFamily != AddressFamily.InterNetwork
                    || parsed.ToString() != address)
                {
                    return false;
                }
            }

            return true;
        }

        // Runs iptables with the arguments as they are, no shell in between, and hands
        // back the exit code and what it printed
        public static (int ExitCode, string Output, string Error) RunIptables(string iptables, IReadOnlyList<string> arguments)
        {
            using Process process = new();

            process.StartInfo.FileName = iptables;

            foreach (string argument in arguments)
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;

            // iptables gets its own empty input, never the pipe the app's commands come in on
            process.StartInfo.RedirectStandardInput = true;

            process.Start();
            process.StandardInput.Close();

            // Both read while it runs. A command that fills either pipe stops and waits
            // for it to be emptied, so waiting for the exit first would never end
            var stdOut = process.StandardOutput.ReadToEndAsync();
            var stdErr = process.StandardError.ReadToEndAsync();

            // "-w 5" waits at most a few seconds for the xtables lock, this is only a backstop
            if (!process.WaitForExit(IptablesTimeout))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception)
                {
                    // It finished after all, or cannot be stopped. Either way the answer
                    // below says the command did not go through
                }

                return (124, "", "iptables did not finish in time");
            }

            return (process.ExitCode, stdOut.GetAwaiter().GetResult(), stdErr.GetAwaiter().GetResult().Trim());
        }

        // One command per line, its arguments separated by tabs. No argument the app sends
        // holds a tab or a line break, and IsAllowed refuses anything else anyway
        public static string EncodeRequest(IReadOnlyList<string> arguments)
        {
            foreach (string argument in arguments)
            {
                if (argument.Length == 0 || argument.IndexOfAny(['\t', '\r', '\n']) >= 0)
                {
                    throw new ArgumentException("An iptables argument cannot be empty or hold a tab or a line break");
                }
            }

            return string.Join('\t', arguments);
        }

        public static string[] DecodeRequest(string line) => line.TrimStart('\uFEFF').Split('\t');

        // The exit code, then what iptables printed on each output in base64, so the
        // line breaks in a rule listing cannot end the answer early
        public static string EncodeResponse(int exitCode, string output, string error)
            => exitCode.ToString(CultureInfo.InvariantCulture) + "\t" + Encode(output) + "\t" + Encode(error);

        public static bool TryDecodeResponse(string line, out int exitCode, out string output, out string error)
        {
            exitCode = 0;
            output = "";
            error = "";

            string[] parts = line.TrimStart('\uFEFF').Split('\t');

            if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out exitCode))
            {
                return false;
            }

            try
            {
                output = Decode(parts[1]);
                error = Decode(parts[2]);

                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        public static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        public static string Decode(string text) => Encoding.UTF8.GetString(Convert.FromBase64String(text));

        private static bool Matches(string?[] command, IReadOnlyList<string> arguments)
        {
            if (command.Length != arguments.Count)
            {
                return false;
            }

            for (int i = 0; i < command.Length; i++)
            {
                bool same = command[i] == null
                    ? IsAddressList(arguments[i])
                    : string.Equals(command[i], arguments[i], StringComparison.Ordinal);

                if (!same)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
