using ServerPickerX.Services.Loggers;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ServerPickerX.Services.SystemFirewalls
{
    // Runs the app's iptables commands on Linux with the rights they need, and asks for the
    // password at most once per session.
    //
    // The first command starts IptablesHelper as root, and every command after it goes
    // through that same helper until the app closes. The helper is started with "sudo -n"
    // when that works without a password (sudo was just used in the terminal the app was
    // started from, or the system lets this user run it without one), and otherwise with
    // pkexec, which shows the desktop's own password window. The app never sees the
    // password, and nothing has to stay open behind it. When the app itself runs as root,
    // the commands run directly.
    //
    // One instance for the whole app (registered as a singleton), so every firewall
    // service shares the one helper
    public sealed class LinuxIptablesRunner(ILoggerService _loggerService)
    {
        // The password window waits for the person, and no answer counts as a no
        private static readonly TimeSpan PasswordTimeout = TimeSpan.FromMinutes(3);

        private static readonly TimeSpan NoPasswordTimeout = TimeSpan.FromSeconds(15);

        // iptables waits at most a few seconds for its lock, this is only a backstop
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

        private static readonly UTF8Encoding Utf8WithoutMark = new(encoderShouldEmitUTF8Identifier: false);

        // How pkexec ends when the person closes its password window. GNOME's window makes
        // it exit with 126. KDE's window, closed or given a wrong password three times, makes
        // it exit with 127 and say "Not authorized", the same 127 it uses for real errors,
        // so for those the line it printed tells them apart (pkexec does not translate it)
        private const int PasswordWindowDismissed = 126;

        private const int PkexecFailed = 127;

        private const string PasswordNotGiven = "Error executing command as another user: Not authorized";

        private readonly SemaphoreSlim _lock = new(1, 1);

        private Process? _helper;

        // Set when the password window was closed, or could not be shown, this session.
        // Reading the rules then stops asking, so the window does not come back on every
        // game switch. Blocking and unblocking still ask, they are what the person has just
        // asked for
        public bool PasswordDeclined { get; private set; }

        // Runs one command and hands back what iptables printed. Anything but a clean exit
        // is thrown with what iptables said. Throws FirewallAccessException, before anything
        // was changed, when the rights could not be had
        public async Task<string> RunAsync(IReadOnlyList<string> arguments, bool mayAsk)
        {
            string request = IptablesHelper.EncodeRequest(arguments);

            // Only ever the app's own commands, the same check the helper makes
            if (!IptablesHelper.IsAllowed(arguments))
            {
                throw new InvalidOperationException("Not a command this app sends: " + string.Join(' ', arguments));
            }

            if (Environment.IsPrivilegedProcess)
            {
                string iptables = IptablesHelper.FindIptables()
                    ?? throw new InvalidOperationException("iptables is not installed");

                (int code, string output, string error) = await Task.Run(() => IptablesHelper.RunIptables(iptables, arguments));

                return CheckExit(arguments, code, output, error);
            }

            await _lock.WaitAsync();

            try
            {
                Process helper = await GetHelperAsync(mayAsk);

                try
                {
                    await helper.StandardInput.WriteLineAsync(request);
                    await helper.StandardInput.FlushAsync();

                    using CancellationTokenSource timeout = new(CommandTimeout);

                    string? answer = await helper.StandardOutput.ReadLineAsync(timeout.Token);

                    if (answer != null && IptablesHelper.TryDecodeResponse(answer, out int exitCode, out string output, out string error))
                    {
                        return CheckExit(arguments, exitCode, output, error);
                    }
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    await _loggerService.LogWarningAsync("The firewall helper stopped answering: " + ex.Message);
                }

                // Gone, or answering nonsense. It is started again with the next command,
                // with a password window again if one is needed
                StopHelper();

                throw new InvalidOperationException("The firewall helper stopped answering");
            }
            finally
            {
                _lock.Release();
            }
        }

        private async Task<Process> GetHelperAsync(bool mayAsk)
        {
            if (_helper != null && !_helper.HasExited)
            {
                return _helper;
            }

            StopHelper();

            List<string> helperCommand = GetHelperCommand();

            (Process? helper, _) = await TryStartHelperAsync("sudo", ["-n", .. helperCommand], NoPasswordTimeout);

            if (helper == null)
            {
                if (!mayAsk)
                {
                    throw new FirewallAccessException(
                        "the firewall rules can only be read with the password, and it was not asked for here",
                        passwordWindowClosed: true
                        );
                }

                // Without a desktop password window pkexec would ask in a terminal instead,
                // and with the app started from a menu there is none to ask in
                (helper, bool windowClosed) = await TryStartHelperAsync("pkexec", ["--disable-internal-agent", .. helperCommand], PasswordTimeout);

                if (helper == null)
                {
                    // Either way, reading the rules stops asking for the rest of the session
                    PasswordDeclined = true;

                    throw new FirewallAccessException(
                        windowClosed
                            ? "the password was not given in the password window"
                            : "the password window could not be shown or could not start the helper, see the lines above",
                        windowClosed
                        );
                }
            }

            PasswordDeclined = false;
            _helper = helper;

            await _loggerService.LogInfoAsync("Firewall helper started for this session");

            return helper;
        }

        // The app's own executable, so the helper is the very same program the person
        // started. Run through "dotnet", as in development, the app's dll goes with it
        private static List<string> GetHelperCommand()
        {
            string executable = Environment.ProcessPath
                ?? throw new FirewallAccessException("the app could not find its own executable", passwordWindowClosed: false);

            List<string> command = [executable];

            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string appDll = Path.Combine(AppContext.BaseDirectory, "DeadlockServerPicker.dll");

                if (File.Exists(appDll))
                {
                    command.Add(appDll);
                }
            }

            command.Add(IptablesHelper.Argument);

            return command;
        }

        // Hands back the helper once it said it is ready, or null and whether that was
        // the person closing the password window (or leaving it unanswered)
        private async Task<(Process? Helper, bool WindowClosed)> TryStartHelperAsync(string launcher, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Process process = new();

            process.StartInfo.FileName = launcher;

            foreach (string argument in arguments)
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardInput = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.StandardInputEncoding = Utf8WithoutMark;
            process.StartInfo.StandardOutputEncoding = Utf8WithoutMark;
            process.StartInfo.StandardErrorEncoding = Utf8WithoutMark;

            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                // Not installed on this system
                await _loggerService.LogInfoAsync($"Could not start {launcher}: {ex.Message}");

                process.Dispose();

                return (null, false);
            }

            // Kept emptying for as long as the process lives, so whatever the launcher says
            // can never fill the pipe and stall it. Logged when the helper does not start
            Task<string> launcherSaid = process.StandardError.ReadToEndAsync();

            string? firstLine = null;
            bool timedOut = false;

            try
            {
                using CancellationTokenSource cancel = new(timeout);

                firstLine = await process.StandardOutput.ReadLineAsync(cancel.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
            }

            if (firstLine == IptablesHelper.ReadyLine)
            {
                return (process, false);
            }

            if (timedOut)
            {
                // Stopping pkexec takes its unanswered password window away with it
                try
                {
                    process.Kill();
                }
                catch (Exception)
                {
                    // Already gone, or past the point where this app may stop it
                }
            }

            // A helper that did start ends by itself once its input is closed
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception)
            {
                // Nothing more to close
            }

            int? exitCode = null;

            try
            {
                using CancellationTokenSource exitWait = new(TimeSpan.FromSeconds(5));

                await process.WaitForExitAsync(exitWait.Token);

                exitCode = process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                // Still running, its input is closed and it ends by itself
            }

            string reason = firstLine != null && firstLine.StartsWith(IptablesHelper.FailedPrefix, StringComparison.Ordinal)
                ? SafeDecode(firstLine[IptablesHelper.FailedPrefix.Length..])
                : timedOut ? "no answer in time" : "";

            string said = exitCode != null ? (await launcherSaid).Trim() : "";

            await _loggerService.LogInfoAsync(
                $"{launcher} did not start the firewall helper (exit {exitCode?.ToString() ?? "unknown"}): {reason} {said}".Trim()
                );

            process.Dispose();

            return (null, timedOut || WasPasswordNotGiven(exitCode, said));
        }

        // Whether pkexec ended because the person did not give the password, as opposed to
        // a password window that could not be shown or a helper that could not be started
        public static bool WasPasswordNotGiven(int? exitCode, string launcherSaid)
            => exitCode == PasswordWindowDismissed
            || (exitCode == PkexecFailed && launcherSaid.Contains(PasswordNotGiven, StringComparison.Ordinal));

        private static string SafeDecode(string text)
        {
            try
            {
                return IptablesHelper.Decode(text);
            }
            catch (FormatException)
            {
                return text;
            }
        }

        private void StopHelper()
        {
            if (_helper == null)
            {
                return;
            }

            // The helper ends by itself once its input is closed. It runs as root, so this
            // app could not stop it any other way
            try
            {
                _helper.StandardInput.Close();
            }
            catch (Exception)
            {
                // Already closed
            }

            _helper.Dispose();
            _helper = null;
        }

        private static string CheckExit(IReadOnlyList<string> arguments, int exitCode, string output, string error)
        {
            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    $"iptables {string.Join(' ', arguments)} exited with {exitCode}: {error.Trim()}"
                    );
            }

            return output;
        }
    }
}
