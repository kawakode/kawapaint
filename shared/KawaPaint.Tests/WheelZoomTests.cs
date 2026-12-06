using System;
using KawaPaint.App.Core;
using Xunit;

namespace KawaPaint.Tests;

/// <summary>Trackpad zoom: tiny wheel deltas must zoom a little, not a full step each.</summary>
public class WheelZoomTests
{
    [Fact]
    public void OneMouseNotchIsOneStep()
    {
        Assert.Equal(1.2, WheelZoom.Factor(1, 1), 6);
        Assert.Equal(1 / 1.2, WheelZoom.Factor(-1, 1), 6);
    }

    [Fact]
    public void TrackpadDeltasAddUpToTheSameZoomAsOneNotch()
    {
        // A macOS trackpad reports one notch's worth of scrolling as many events of ~0.02.
        double zoom = 1;
        for (int i = 0; i < 50; i++) zoom *= WheelZoom.Factor(0.02, 1);
        Assert.Equal(1.2, zoom, 6);
        Assert.True(WheelZoom.Factor(0.02, 1) < 1.01);
    }

    [Fact]
    public void ASingleEventNeverJumpsPastOneNotch()
    {
        // Browsers report a notch as delta 2; a fast flick can spike higher.
        Assert.Equal(1.2, WheelZoom.Factor(2, 1), 6);
        Assert.Equal(1.2, WheelZoom.Factor(40, 1), 6);
    }

    [Fact]
    public void SensitivityScalesAndIsClamped()
    {
        Assert.Equal(Math.Pow(1.2, 0.5), WheelZoom.Factor(1, 0.5), 6);
        Assert.Equal(WheelZoom.Factor(1, WheelZoom.MaxSensitivity), WheelZoom.Factor(1, 100), 6);
        Assert.Equal(WheelZoom.Factor(1, WheelZoom.MinSensitivity), WheelZoom.Factor(1, 0), 6);
        Assert.Equal(1, WheelZoom.Factor(0, 1));
        Assert.Equal(1, WheelZoom.Factor(double.NaN, 1));
    }

    [Fact]
    public void PinchFollowsTheMagnification()
    {
        Assert.Equal(1.05, WheelZoom.PinchFactor(0.05, 1), 6);
        Assert.Equal(1.025, WheelZoom.PinchFactor(0.05, 0.5), 6);
        Assert.True(WheelZoom.PinchFactor(-5, 3) > 0);
    }

    [Fact]
    public void DefaultSettingsKeepTheNotchStep()
    {
        var settings = new AppSettings();
        Assert.Equal(1.0, settings.Drawing.ZoomSensitivity);
        Assert.False(settings.Drawing.ScrollPans);
    }
}
