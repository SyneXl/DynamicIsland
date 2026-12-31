using System.Diagnostics;
using System.Windows.Media;

namespace DynamicIsland;

sealed class FrameLoop
{
    const double LongestStep = 0.05;

    readonly Func<double, bool> _advance;
    public double ShortestStep { get; set; }
    long _last;
    readonly bool _usePresentationTime;
    TimeSpan? _lastFrame;

    public FrameLoop(Func<double, bool> advance, double shortestStep = 0, bool usePresentationTime = false)
    {
        _advance = advance;
        _usePresentationTime = usePresentationTime;
        ShortestStep = shortestStep;
    }

    public bool Running { get; private set; }

    public void Start()
    {
        if (Running) return;
        Running = true;
        _lastFrame = null;
        _last = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRendering;
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    void OnRendering(object? sender, EventArgs e)
    {
        if (!Running) return;
        var frame = ((RenderingEventArgs)e).RenderingTime;
        // Layout can raise Rendering twice for the same presentation. Advance once,
        // using the same clock as WPF's fade and scale animations for shape springs.
        if (frame == _lastFrame) return;
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        if (elapsed <= 0 || elapsed < ShortestStep) return;

        if (_usePresentationTime && _lastFrame is { } previous && frame > previous)
            elapsed = (frame - previous).TotalSeconds;
        _lastFrame = frame;
        _last = now;
        if (!AdvanceSafely(Math.Min(elapsed, LongestStep))) Stop();
    }

    bool AdvanceSafely(double dt)
    {
        try
        {
            return _advance(dt);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return false;
        }
    }
}
