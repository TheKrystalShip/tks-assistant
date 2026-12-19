using System.Runtime.CompilerServices;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A text a test compares with the file of the same name under <c>Goldens/</c> beside the tests' sources, recorded from
/// the code as it stood when the behaviour it holds was settled. A run with <c>HARNESS_WRITE_GOLDENS=1</c> writes the
/// file instead, for recording one; a golden is committed and compared, never rewritten to make a test pass.
/// </summary>
internal static class Golden
{
    public static void Match(string name, string actual, [CallerFilePath] string caller = "")
    {
        var path = Path.Combine(Path.GetDirectoryName(caller)!, "Goldens", name);
        if (Environment.GetEnvironmentVariable("HARNESS_WRITE_GOLDENS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, actual);
            return;
        }

        File.Exists(path).Should().BeTrue($"the golden {name} is recorded");
        actual.Should().Be(File.ReadAllText(path), $"the golden {name} holds what the code did when it was recorded");
    }
}
