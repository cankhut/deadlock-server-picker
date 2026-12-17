using ServerPickerX.Services.SystemFirewalls;

namespace ServerPickerX.Tests.Services.SystemFirewalls
{
    // A closed password window gets a calm "nothing was changed", and only a real failure
    // gets the error. The lines are the ones pkexec prints
    public class LinuxIptablesRunnerTests
    {
        [Theory]
        // GNOME's window closed
        [InlineData(126, "Error executing command as another user: Request dismissed")]
        // KDE's window closed, or a wrong password three times
        [InlineData(127, "Error executing command as another user: Not authorized\n\nThis incident has been reported.")]
        public void AClosedPasswordWindowCountsAsNoPassword(int exitCode, string pkexecSaid)
        {
            Assert.True(LinuxIptablesRunner.WasPasswordNotGiven(exitCode, pkexecSaid));
        }

        [Theory]
        [InlineData(127, "Error executing command as another user: No authentication agent found.")]
        [InlineData(127, "Cannot run program /home/user/dsp/DeadlockServerPicker: No such file or directory")]
        [InlineData(127, "")]
        [InlineData(1, "sudo: a password is required")]
        [InlineData(250, "")]
        [InlineData(null, "")]
        public void ARealFailureIsNotTakenForAClosedWindow(int? exitCode, string launcherSaid)
        {
            Assert.False(LinuxIptablesRunner.WasPasswordNotGiven(exitCode, launcherSaid));
        }
    }
}
