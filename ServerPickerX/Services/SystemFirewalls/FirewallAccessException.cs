using System;

namespace ServerPickerX.Services.SystemFirewalls
{
    // Linux only: the app was not given the rights to change the firewall. Thrown before
    // anything was changed, so every card is still right.
    // PasswordWindowClosed is the person's own choice (closed, left unanswered, or the wrong
    // password given too many times); false is a password window that could not be shown or
    // could not start the helper, which the log explains
    public class FirewallAccessException(string message, bool passwordWindowClosed) : Exception(message)
    {
        public bool PasswordWindowClosed { get; } = passwordWindowClosed;
    }
}
