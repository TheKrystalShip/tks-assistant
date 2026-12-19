using System.Net.Sockets;

using TheKrystalShip.Hosting;

namespace TheKrystalShip.Harness.Tests;

/// <summary>The harness answers programs on this machine alone, and refuses to start on any other address.</summary>
public class ListenTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8082")]
    [InlineData("http://localhost:8082")]
    [InlineData("http://[::1]:8082")]
    [InlineData("http://127.0.0.1:8082;http://[::1]:8082")]
    [InlineData("unix:/run/tks-assistant/harness.sock")]
    public void A_loopback_address_or_a_socket_is_taken(string listen) =>
        new Action(() => LocalAddress.RequireLoopback(listen, "Harness:Listen")).Should().NotThrow();

    [Theory]
    [InlineData("http://0.0.0.0:8082")]
    [InlineData("http://*:8082")]
    [InlineData("http://+:8082")]
    [InlineData("http://[::]:8082")]
    [InlineData("http://192.168.1.10:8082")]
    [InlineData("http://example.com:8082")]
    [InlineData("http://127.0.0.1:8082;http://0.0.0.0:8083")]
    public void An_address_beyond_this_machine_is_refused(string listen) =>
        new Action(() => LocalAddress.RequireLoopback(listen, "Harness:Listen")).Should().Throw<InvalidOperationException>().WithMessage("*not a loopback address*");

    [Fact]
    public void The_harness_does_not_start_beyond_loopback()
    {
        var start = () => HarnessHost.Build(["--Harness:Listen=http://0.0.0.0:8082"]);

        start.Should().Throw<InvalidOperationException>().WithMessage("*Harness:Listen*not a loopback address*");
    }

    private static string SocketPath() => Path.Combine(Path.GetTempPath(), "listen-" + Guid.NewGuid().ToString("N") + ".sock");

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "close")]
    private static extern int CloseDescriptor(int fd);

    [Fact]
    public void A_socket_file_nobody_answers_on_is_cleared_for_the_listener()
    {
        if (OperatingSystem.IsWindows())
            return;

        // A process killed outright closes its socket without removing the file, which .NET's own close would remove.
        var path = SocketPath();
        var left = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        left.Bind(new UnixDomainSocketEndPoint(path));
        left.Listen();
        var fd = (int)left.SafeHandle.DangerousGetHandle();
        left.SafeHandle.SetHandleAsInvalid();
        CloseDescriptor(fd);

        File.Exists(path).Should().BeTrue("the killed listener's file is left");
        LocalAddress.ClaimSocket("unix:" + path);

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public void A_socket_a_running_process_answers_on_is_left_to_it()
    {
        var path = SocketPath();
        using var running = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        running.Bind(new UnixDomainSocketEndPoint(path));
        running.Listen();
        try
        {
            var claim = () => LocalAddress.ClaimSocket("unix:" + path);

            claim.Should().Throw<InvalidOperationException>().WithMessage("*Another process listens*");
            File.Exists(path).Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_path_with_no_file_and_an_address_that_is_no_socket_are_left_as_they_are()
    {
        var claimAbsent = () => LocalAddress.ClaimSocket("unix:" + SocketPath());
        var claimTcp = () => LocalAddress.ClaimSocket("http://127.0.0.1:8082");

        claimAbsent.Should().NotThrow();
        claimTcp.Should().NotThrow();
    }
}
