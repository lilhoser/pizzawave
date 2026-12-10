using System.Reflection;
using pizzad;

namespace pizzad.Tests;

public sealed class SetupRecorderDetectionTests
{
    [Theory]
    [InlineData("receiver-pro.service trunk-pro\n", "trunk-recorder.service", "receiver-pro.service", "trunk-pro")]
    [InlineData("trunk-recorder.service trunk-recorder\n", "receiver-pro.service", "trunk-recorder.service", "trunk-recorder")]
    [InlineData("receiver-pro.service trunk-pro\ntrunk-recorder.service trunk-recorder\n", "trunk-recorder.service", "trunk-recorder.service", "trunk-recorder")]
    [InlineData("trunk-recorder.service trunk-recorder\r\nreceiver-pro.service trunk-pro\r\n", "receiver-pro.service", "receiver-pro.service", "trunk-pro")]
    [InlineData("- trunk-pro\nsession-2.scope trunk-pro\nunrelated.service worker\n", "trunk-recorder.service", null, null)]
    public void SelectsTheRunningRecorderService(string processes, string configuredUnit, string? unit, string? process)
    {
        var method = typeof(SetupService).GetMethod("FindRunningRecorder", BindingFlags.NonPublic | BindingFlags.Static)!;
        var actual = ((string Unit, string Process)?)method.Invoke(null, [processes, configuredUnit]);

        Assert.Equal(unit, actual?.Unit);
        Assert.Equal(process, actual?.Process);
    }

    [Theory]
    [InlineData("trunk-recorder.service", false, true)]
    [InlineData("trunk-recorder.service", true, false)]
    [InlineData("receiver-pro.service", true, false)]
    [InlineData("alternate.service", false, false)]
    public void StandardControlsAreLimitedToTheUnitTheyManage(string unit, bool isPro, bool allowed)
    {
        var method = typeof(SetupService).GetMethod("AllowsStandardRecorderControls", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(allowed, method.Invoke(null, [unit, isPro]));
    }
}
