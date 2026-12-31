using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DynamicIsland;

static partial class Program
{
    static int MotionTests(string output)
    {
        Directory.CreateDirectory(output);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        typeof(App).GetField("<SmokeTest>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, true);
        typeof(Settings).GetField("_glass", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, false);
        var window = new MainWindow();
        window.Loaded += (_, _) => { window.Left = -10000; window.Top = -10000; };
        Autostart.Entry entry = new(null, false);
        Set(window, "_autostart", new Autostart(@"C:\New\DynamicIsland.exe", () => entry, cmd => entry = new(cmd, false), _ => true));
        window.Show();
        var panel = typeof(MainWindow).GetNestedType("Panel", BindingFlags.NonPublic)!;
        var width = (Spring)typeof(MainWindow).GetField("_width", Private)!.GetValue(window)!;
        var height = (Spring)typeof(MainWindow).GetField("_height", Private)!.GetValue(window)!;
        var root = (FrameworkElement)window.Content;
        var gaps = new List<double>();
        var clocks = new List<double>();
        int duplicates = 0, layouts = 0;
        long last = 0;
        TimeSpan stamp = TimeSpan.MinValue;
        void Frame(object? obj, EventArgs args)
        {
            long now = Stopwatch.GetTimestamp();
            var time = ((RenderingEventArgs)args).RenderingTime;
            if (stamp == time) { duplicates++; return; }
            if (last != 0)
            {
                gaps.Add(Stopwatch.GetElapsedTime(last, now).TotalMilliseconds);
                clocks.Add((time - stamp).TotalMilliseconds);
            }
            stamp = time;
            last = now;
        }
        void Layout(object? obj, EventArgs args) => layouts++;
        try
        {
            Set(window, "_hovered", true);
            void Show(string page) => Call(window, "ShowPanel", Enum.Parse(panel, page));
            Pump(650); Show("Player"); Pump(530); Show("None"); Pump(600);
            long start = GC.GetAllocatedBytesForCurrentThread();
            root.LayoutUpdated += Layout;
            foreach (var name in new[] { "Player", "None", "Settings", "None", "Player", "None", "Settings", "None" })
            {
                last = 0;
                Show(name);
                CompositionTarget.Rendering += Frame;
                Pump(420);
                CompositionTarget.Rendering -= Frame;
                Check(double.IsFinite(width.Value) && double.IsFinite(height.Value), "finite geometry during " + name);
            }
            root.LayoutUpdated -= Layout;
            double mib = (GC.GetAllocatedBytesForCurrentThread() - start) / 1048576d;
            Check(gaps.Count > 10, "WPF render events sampled");
            static double P(List<double> data, double q) => data.Order().ElementAt((int)((data.Count - 1) * q));
            Console.WriteLine($"tier={RenderCapability.Tier >> 16} uniqueIntervals={gaps.Count} duplicate={duplicates} layouts={layouts} alloc={mib:F2}MiB median={P(gaps,.5):F2}ms p95={P(gaps,.95):F2}ms >12ms={gaps.Count(t=>t>12)} WPF-clock={P(clocks,.5):F2}ms");
            Show("Settings"); Pump(80); Show("None"); Pump(65); Show("Settings"); Pump(1050);
            var view = (FrameworkElement)window.FindName("SettingsView");
            Check(view.IsVisible && view.IsHitTestVisible && view.Opacity > .99 && view.Effect == null, "interrupted transition settles on the requested page");
            var toggle = (System.Windows.Controls.Button)window.FindName("AutostartRow");
            toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); Pump(420);
            Check(entry.Command != null, "settings switch enables the injected startup registration");
            Save(root, Path.Combine(output, "settings.png"));
            toggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); Pump(420);
            Check(entry.Command == null, "settings switch disables automatic startup");
            entry = new(@"C:\Old\DynamicIsland.exe", true);
            Call(window, "SyncAutostart", false, false); Pump(100);
            Save(root, Path.Combine(output, "disabled.png"));
            var pageType = typeof(MainWindow).GetNestedType("View", BindingFlags.NonPublic)!;
            Call(window, "MorphTo", Enum.Parse(pageType, "MediaBig")); Pump(180);
            Call(window, "MorphTo", Enum.Parse(pageType, "Media")); Pump(700);
            var media = (FrameworkElement)window.FindName("MediaView");
            Check(media.ActualWidth > 0 && Math.Abs(media.ActualWidth - width.Target) <= 1, "media width settles without a forced layout pass");
            Show("None"); Pump(1300);
            Check(Math.Abs(height.Value - height.Target) < .01, "collapse settles at target");
            Save(root, Path.Combine(output, "closed.png"));
            Console.WriteLine($"PASS: {_checks} motion checks");
            return 0;
        }
        finally { CompositionTarget.Rendering -= Frame; root.LayoutUpdated -= Layout; window.Close(); }
    }
}
