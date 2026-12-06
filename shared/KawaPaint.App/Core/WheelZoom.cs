// KawaPaint - how far one wheel event zooms.
//
// The canvas used to zoom a fixed 1.2x per wheel event, whatever the event's size. A mouse notch is
// one event of delta 1, so that felt right with a mouse; a trackpad, though, reports the same
// movement as a stream of tiny fractional deltas (macOS divides precise scrolling by 50, Windows
// precision touchpads send fractions of a 120 notch, X11 smooth scrolling and the browser send
// pixel-sized steps), and every one of those tiny events zoomed a full step: a millimetre on the
// pad was a huge zoom. Zooming in proportion to the delta keeps one notch at one step and makes a
// trackpad glide.

using System;

namespace KawaPaint.App.Core;

public static class WheelZoom
{
    /// <summary>Zoom factor of one mouse-wheel notch (delta 1) at sensitivity 1.</summary>
    public const double NotchFactor = 1.2;

    public const double MinSensitivity = 0.1;
    public const double MaxSensitivity = 3.0;

    /// <summary>
    /// The factor to multiply the zoom by for one wheel event. Proportional to the delta, so many
    /// small trackpad deltas add up to what one notch of the same total would do. A single event
    /// never goes past one notch: browsers report a notch as delta 2 and fast flicks can spike,
    /// and neither should jump further than a mouse notch does.
    /// </summary>
    public static double Factor(double delta, double sensitivity, double notchFactor = NotchFactor)
    {
        if (delta == 0 || double.IsNaN(delta)) return 1;
        double notches = Math.Clamp(delta, -1, 1) * ClampSensitivity(sensitivity);
        return Math.Pow(notchFactor, notches);
    }

    /// <summary>
    /// The factor for one touchpad magnify (pinch) event; <paramref name="magnification"/> is the
    /// relative change macOS reports (0.05 = 5 % bigger).
    /// </summary>
    public static double PinchFactor(double magnification, double sensitivity)
    {
        if (double.IsNaN(magnification)) return 1;
        double m = Math.Clamp(magnification, -0.5, 0.5) * ClampSensitivity(sensitivity);
        return Math.Max(0.1, 1 + m);
    }

    public static double ClampSensitivity(double sensitivity) =>
        double.IsNaN(sensitivity) ? 1 : Math.Clamp(sensitivity, MinSensitivity, MaxSensitivity);
}
