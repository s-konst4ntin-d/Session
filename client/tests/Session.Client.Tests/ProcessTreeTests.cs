using Session.Client.Core.Processes;

namespace Session.Client.Tests;

public class ProcessTreeTests
{
    private static Dictionary<int, ProcessEntry> Map(params ProcessEntry[] entries) =>
        entries.ToDictionary(e => e.Pid);

    [Fact]
    public void BrowserAudioChild_ResolvesToRootBrowserProcess()
    {
        var map = Map(
            new(100, 4, "explorer"),
            new(200, 100, "chrome"),      // главный процесс браузера
            new(300, 200, "chrome"),      // сетевой/аудио-процесс
            new(400, 300, "chrome"));

        Assert.Equal(200, ProcessTree.FindCaptureRoot(400, map));
        Assert.Equal(200, ProcessTree.FindCaptureRoot(200, map));
    }

    [Fact]
    public void ParentWithDifferentName_IsNotClimbed()
    {
        var map = Map(
            new(10, 1, "Telegram"),
            new(20, 10, "helper"));

        Assert.Equal(20, ProcessTree.FindCaptureRoot(20, map));
        Assert.Equal(10, ProcessTree.FindCaptureRoot(10, map));
    }

    [Fact]
    public void NameComparison_IgnoresCase()
    {
        var map = Map(new(1, 0, "Zoom"), new(2, 1, "zoom"));

        Assert.Equal(1, ProcessTree.FindCaptureRoot(2, map));
    }

    [Fact]
    public void UnknownPid_ReturnsItself()
    {
        Assert.Equal(777, ProcessTree.FindCaptureRoot(777, Map()));
    }

    [Fact]
    public void ParentCycle_DoesNotLoopForever()
    {
        var map = Map(new(1, 2, "app"), new(2, 1, "app"));

        var root = ProcessTree.FindCaptureRoot(1, map);

        Assert.Contains(root, new[] { 1, 2 });
    }

    [Theory]
    [InlineData("chrome", true)]
    [InlineData("msedge.exe", true)]
    [InlineData("Firefox", true)]
    [InlineData("Telegram", false)]
    [InlineData("Zoom", false)]
    public void IsBrowser_DetectsKnownBrowsers(string name, bool expected)
    {
        Assert.Equal(expected, ProcessTree.IsBrowser(name));
    }
}
