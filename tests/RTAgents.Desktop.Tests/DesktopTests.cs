using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using RTAgents.Core.Api;
using RTAgents.Desktop;
using RTAgents.Desktop.Controls;
using RTAgents.Desktop.ViewModels;
using RTAgents.Desktop.Views;
using RTAgents.Imaging;

[assembly: AvaloniaTestApplication(typeof(RTAgents.Desktop.Tests.TestApp))]

namespace RTAgents.Desktop.Tests;

public static class TestApp
{
    // Real Skia rendering (not the null renderer) so frames can be captured and checked.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// <summary>Screenshots go here so a human (or reviewer) can look at them.</summary>
    public static string ScreenshotDir
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("RTAGENTS_SCREENSHOTS") ?? Path.Combine(Path.GetTempPath(), "rtagents-screens");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static WriteableBitmap Capture(Window w, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = w.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame rendered.");
#pragma warning disable CS0618 // Avalonia 12 prefers an encoder-options overload; PNG defaults are what we want here.
        frame.Save(Path.Combine(ScreenshotDir, name + ".png"));
#pragma warning restore CS0618
        return frame;
    }

    public static async Task Pump(int ms = 50)
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(ms);
        Dispatcher.UIThread.RunJobs();
    }
}

public sealed class InMemoryServer : WebApplicationFactory<Program>
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "rtagents-desk-" + Guid.NewGuid().ToString("N")[..8]);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("RTAgents:DataDirectory", _data);
    }
}

public class ImagingViewTests
{
    private static (Window Window, ImagingViewModel Vm, MprView Axial) ViewerWindow()
    {
        var vm = new ImagingViewModel();
        vm.LoadPhantom();
        var axial = new MprView { Imaging = vm, Plane = Plane.Axial };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,2*"), RowDefinitions = new RowDefinitions("*,*") };
        Grid.SetRowSpan(axial, 2);
        var coronal = new MprView { Imaging = vm, Plane = Plane.Coronal };
        var sagittal = new MprView { Imaging = vm, Plane = Plane.Sagittal };
        Grid.SetColumn(coronal, 1);
        Grid.SetColumn(sagittal, 1);
        Grid.SetRow(sagittal, 1);
        grid.Children.AddRange([axial, coronal, sagittal]);
        var window = new Window { Width = 1200, Height = 700, Content = grid };
        window.Show();
        return (window, vm, axial);
    }

    [AvaloniaFact]
    public void Viewer_renders_ct_with_dose_wash_and_contours_in_three_planes()
    {
        var (window, _, _) = ViewerWindow();
        var frame = TestApp.Capture(window, "mpr-phantom");

        using var fb = frame.Lock();
        int coloured = 0, grey = 0, total = 0;
        unsafe
        {
            var p = (uint*)fb.Address;
            for (int y = 0; y < fb.Size.Height; y += 4)
            for (int x = 0; x < fb.Size.Width; x += 4)
            {
                var c = p[y * fb.RowBytes / 4 + x];
                int r = (int)((c >> 16) & 0xFF), g = (int)((c >> 8) & 0xFF), b = (int)(c & 0xFF);
                total++;
                if (Math.Abs(r - g) > 40 || Math.Abs(g - b) > 40) coloured++;      // dose wash / contours
                else if (r > 30) grey++;                                           // CT tissue
            }
        }
        Assert.True(grey > total / 10, $"CT not visible ({grey}/{total} grey samples)");
        Assert.True(coloured > total / 100, $"Dose/contours not visible ({coloured}/{total} coloured samples)");
    }

    [AvaloniaFact]
    public async Task Wheel_scrolls_slices_and_click_moves_the_shared_crosshair()
    {
        var (window, vm, axial) = ViewerWindow();
        TestApp.Capture(window, "mpr-before");
        var g = vm.Image!.Ct.Geometry;
        int Axial() => SliceExtractor.IndexOf(g, Plane.Axial, vm.Crosshair);
        var k0 = Axial();

        window.MouseWheel(new Point(300, 350), new Vector(0, 1));
        await TestApp.Pump();
        Assert.Equal(k0 + 1, Axial());                                       // exactly one slice up
        window.MouseWheel(new Point(300, 350), new Vector(0, -1));
        window.MouseWheel(new Point(300, 350), new Vector(0, -1));
        await TestApp.Pump();
        Assert.Equal(k0 - 1, Axial());

        var before = vm.Crosshair;
        window.MouseDown(new Point(250, 300), MouseButton.Left);
        window.MouseUp(new Point(250, 300), MouseButton.Left);
        await TestApp.Pump();
        Assert.NotEqual(before.X, vm.Crosshair.X);
        Assert.Equal(k0 - 1, Axial());                                       // clicking an axial view keeps the slice
        Assert.Contains("HU", vm.Probe);

        var w0 = vm.Window.Width;
        window.MouseDown(new Point(300, 300), MouseButton.Right);
        window.MouseMove(new Point(360, 300));
        window.MouseUp(new Point(360, 300), MouseButton.Right);
        await TestApp.Pump();
        Assert.True(vm.Window.Width > w0);                                  // right-drag right widens the window
    }
}

public class MainWindowTests
{
    [AvaloniaFact]
    public async Task Desktop_app_signs_in_and_reviews_a_plan_against_the_server()
    {
        await using var server = new InMemoryServer();
        _ = server.Server;   // start
        var vm = new MainViewModel(server.Server.BaseAddress.ToString(), server.Server.CreateHandler(), () => server.Server.CreateHandler());
        var window = new MainWindow { DataContext = vm, Width = 1400, Height = 900 };
        window.Show();

        await WaitFor(() => vm.Session.IsDevelopmentSignIn);
        TestApp.Capture(window, "desktop-signin");

        await vm.SignInAsCommand.ExecuteAsync(vm.DevUsers.Single(u => u.Name == "alice"));
        await WaitFor(() => vm.Session.IsSignedIn && vm.CanStartJobs);

        vm.NewJobLabel = "Desktop review";
        await vm.StartJobCommand.ExecuteAsync(null);
        await WaitFor(() => vm.SelectedJob is not null,
            () => $"jobs {vm.Jobs.Jobs.Count}, recent {vm.RecentPlans.Count}, job error '{vm.Jobs.Error}', busy {vm.Jobs.Busy}, detail {vm.Detail.JobId}");
        await WaitFor(async () => { await vm.Detail.RefreshAsync(true); return vm.Detail.Pending?.Kind == "spec"; }, () => Describe(vm));
        Assert.True(vm.Detail.CanReview);
        await vm.ApproveCommand.ExecuteAsync(null);

        await WaitFor(async () => { await vm.Detail.RefreshAsync(true); return vm.Detail.Pending?.Role == "Planner"; }, () => Describe(vm));
        Assert.NotEmpty(vm.Detail.Goals);
        await TestApp.Pump(200);

        // Top right: the job is in Recent plans and stays selected while live updates replace its record.
        Assert.Contains(vm.RecentPlans, j => j.Id == vm.SelectedJob!.Id);
        Assert.Equal(vm.RecentPlans.OrderByDescending(j => j.UpdatedUtc).Select(j => j.Id), vm.RecentPlans.Select(j => j.Id));
        var id = vm.SelectedJob!.Id;
        await vm.RefreshCommand.ExecuteAsync(null);
        await TestApp.Pump(100);
        Assert.Equal(id, vm.SelectedJob?.Id);

        // Middle: the report shows the DVH chart for the selected plan.
        var dvh = window.GetVisualDescendantsOfType<DvhChart>().Single();
        Assert.NotNull(dvh.Dvh);
        Assert.NotEmpty(dvh.Dvh!.Curves);
        dvh.BringIntoView();
        await TestApp.Pump(200);
        TestApp.Capture(window, "desktop-dvh");

        // Bottom right: the chat shows agent activity in time order, and can hide it.
        await WaitFor(() => vm.Conversation.Items.Any(i => i.IsActivity));
        Assert.Equal(vm.Conversation.Items.OrderBy(i => i.Utc).Select(i => i.Utc), vm.Conversation.Items.Select(i => i.Utc));
        Assert.NotNull(vm.Conversation.LatestActivity);
        TestApp.Capture(window, "desktop-plan-review");
        vm.Conversation.ShowActivity = false;
        Assert.DoesNotContain(vm.Conversation.Items, i => i.IsActivity);
        vm.Conversation.ShowActivity = true;
        Assert.Contains(vm.Conversation.Items, i => i.IsActivity);

        vm.Imaging.LoadPhantom();
        var tabs = window.GetVisualDescendantsOfType<TabControl>().Single();
        tabs.SelectedIndex = 1;   // Report, Imaging
        await TestApp.Pump(200);
        TestApp.Capture(window, "desktop-imaging");

        await vm.CancelJobCommand.ExecuteAsync(null);
    }

    private static string Describe(MainViewModel vm) =>
        $"job {vm.Detail.JobId} {vm.Detail.Job?.Status} phase {vm.Detail.Job?.Phase} pending {vm.Detail.Pending?.Kind}/{vm.Detail.Pending?.Role} " +
        $"error '{vm.Detail.Error}' failure '{vm.Detail.Job?.FailureReason}' last event '{vm.Detail.Events.LastOrDefault()?.Message}'";

    private static async Task WaitFor(Func<bool> condition, Func<string>? describe = null) => await WaitFor(() => Task.FromResult(condition()), describe);

    private static async Task WaitFor(Func<Task<bool>> condition, Func<string>? describe = null)
    {
        // Generous: the first run after a build starts the in-memory server and JIT-compiles everything cold.
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await TestApp.Pump();
        }
        Assert.Fail("Timed out waiting for the UI." + (describe is null ? "" : " State: " + describe()));
    }
}

public class WorkspaceTests
{
    [Theory]
    [InlineData(0, "just now")]
    [InlineData(300, "5 min ago")]
    [InlineData(3 * 3600 + 60, "3 h ago")]
    [InlineData(2 * 86400 + 60, "2 d ago")]
    public void Recent_plans_show_how_long_ago_they_changed(int secondsAgo, string text)
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(text, Converters.AgoText(now.AddSeconds(-secondsAgo), now));
    }

    [Fact]
    public void Dvh_markers_place_dose_volume_goals_and_skip_others()
    {
        var goals = new List<RTAgents.Core.Domain.GoalEvaluation>
        {
            Goal("V70Gy", 15, met: true),
            Goal("D95%", 76, met: false),
            Goal("Dmax", 80, met: true),
        };
        var m = DvhChart.Markers(goals).ToList();
        Assert.Equal(2, m.Count);
        Assert.Equal((70.0, 15.0, true), m[0]);
        Assert.Equal((76.0, 95.0, false), m[1]);
    }

    [AvaloniaFact]
    public void Dvh_chart_draws_curves()
    {
        var chart = new DvhChart
        {
            Dvh = new DvhExport(1, [new DvhSeries("PTV", [[0, 100], [70, 98], [78, 0]]), new DvhSeries("Rectum", [[0, 100], [40, 30], [75, 0]])]),
            Goals = [Goal("V70Gy", 15, met: true)],
        };
        var window = new Window { Width = 700, Height = 420, Content = chart };
        window.Show();
        var frame = TestApp.Capture(window, "dvh-chart");
        using var fb = frame.Lock();
        int coloured = 0;
        unsafe
        {
            var p = (uint*)fb.Address;
            for (int y = 0; y < fb.Size.Height; y += 2)
            for (int x = 0; x < fb.Size.Width; x += 2)
            {
                var c = p[y * fb.RowBytes / 4 + x];
                int r = (int)((c >> 16) & 0xFF), g = (int)((c >> 8) & 0xFF), b = (int)(c & 0xFF);
                if (Math.Abs(r - g) > 60 || Math.Abs(g - b) > 60) coloured++;
            }
        }
        Assert.True(coloured > 200, $"DVH curves not visible ({coloured} coloured samples)");
    }

    private static RTAgents.Core.Domain.GoalEvaluation Goal(string metric, double target, bool met) =>
        new(metric, "PTV", metric, RTAgents.Core.Domain.Comparator.LessOrEqual, target, target, metric.StartsWith('V') ? "%" : "Gy",
            RTAgents.Core.Domain.PriorityTier.OarSparing, met, 0);
}

internal static class VisualTreeExtensions
{
    public static IEnumerable<T> GetVisualDescendantsOfType<T>(this Avalonia.Visual root) where T : Avalonia.Visual =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<T>();
}
