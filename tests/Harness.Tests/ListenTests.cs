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
        new Action(() => HarnessHost.RequireLoopback(listen)).Should().NotThrow();

    [Theory]
    [InlineData("http://0.0.0.0:8082")]
    [InlineData("http://*:8082")]
    [InlineData("http://+:8082")]
    [InlineData("http://[::]:8082")]
    [InlineData("http://192.168.1.10:8082")]
    [InlineData("http://example.com:8082")]
    [InlineData("http://127.0.0.1:8082;http://0.0.0.0:8083")]
    public void An_address_beyond_this_machine_is_refused(string listen) =>
        new Action(() => HarnessHost.RequireLoopback(listen)).Should().Throw<InvalidOperationException>().WithMessage("*not a loopback address*");

    [Fact]
    public void The_harness_does_not_start_beyond_loopback()
    {
        var start = () => HarnessHost.Build(["--Harness:Listen=http://0.0.0.0:8082"]);

        start.Should().Throw<InvalidOperationException>().WithMessage("*Harness:Listen*not a loopback address*");
    }
}
