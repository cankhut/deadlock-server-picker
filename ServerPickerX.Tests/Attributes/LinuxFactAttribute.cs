namespace ServerPickerX.Tests.Attributes
{
    // Runs a test only on Linux as a regular user: the shared ICMP socket and the Linux-only
    // ping limit only exist there, and root would use a different path
    public sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute()
        {
            if (!OperatingSystem.IsLinux())
            {
                Skip = "Requires Linux";
            }
            else if (Environment.IsPrivilegedProcess)
            {
                Skip = "Requires a non-root user";
            }
        }
    }
}
