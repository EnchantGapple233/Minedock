using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MineDock.App;
using MineDock.Core;

internal static class DownloadControlChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    internal static async Task Run(Func<MainWindow> create, string folder, Action<bool, string> check)
    {
        var bytes = new byte[1024 * 1024];
        new Random(42).NextBytes(bytes);
        using var fixture = new DownloadFixture(bytes);
        var window = create();
        var network = (Network)typeof(MainWindow).GetField("_network", Private)!.GetValue(window)!;
        var field = typeof(Network).GetField("_client", Private)!;
        ((HttpClient)field.GetValue(network)!).Dispose();
        field.SetValue(network, new HttpClient(fixture));
        var vm = window.Vm;
        var pause = (Button)window.FindName("PauseDownloadButton");
        var cancel = (Button)window.FindName("CancelTaskButton");
        var speed = (TextBlock)window.FindName("DownloadRateText");
        var eta = (TextBlock)window.FindName("DownloadEtaText");
        var path = Path.Combine(folder, "download-ui-sample.bin");
        var file = new PlannedFile
        {
            Url = "https://downloads.example.invalid/sample.bin", Label = "界面测试样本",
            Destination = path, Size = bytes.Length, HashAlgorithm = "SHA256",
            Hash = Convert.ToHexString(SHA256.HashData(bytes))
        };
        var plan = new InstallPlan { Title = "下载测试样本", Destination = path, Type = "仅下载", TargetId = "仅下载" };
        plan.Add(file);
        try
        {
            window.Width = 1080;
            window.Height = 740;
            ((RadioButton)window.FindName("NavTasks")).IsChecked = true;
            check(((TextBlock)window.FindName("AppVersionText")).Text == UpdateService.CurrentVersion,
                "Title bar and updater display the same application version");
            check(!pause.IsEnabled && !cancel.IsEnabled && !speed.IsVisible && !eta.IsVisible,
                "Idle tasks hide download metrics and disable transport controls");
            typeof(MainWindow).GetMethod("ShowPlan", Private)!.Invoke(window, [plan]);
            Click((Button)window.FindName("ExecutePlanButton"));
            await Until(() => fixture.Blocked == 1 && vm.DownloadRate != "0 B/s" && vm.DownloadEta != "—" && pause.IsEnabled);
            check(speed.Text == vm.DownloadRate && eta.Text == vm.DownloadEta && speed.IsVisible && eta.IsVisible &&
                (string)pause.ToolTip == "暂停下载" && ((Icon)pause.Content).Kind == "pause" && cancel.IsEnabled &&
                vm.History.Any(entry => entry.Id == plan.Id && entry.Status == "进行中"),
                "Actual task controls display the observed speed, ETA and pause action");
            App.ApplyTheme("Dark");
            await Capture(window, "download-active-dark", folder, check);

            Click(pause);
            await Until(() => vm.TransferState == DownloadState.Paused && (string)pause.ToolTip == "继续下载");
            check(vm.Running && cancel.IsEnabled && pause.IsEnabled && speed.Text == "0 B/s" && eta.Text == "—" &&
                vm.Progress > 0 && vm.Progress < 90 && vm.ProgressTitle.Contains("已暂停") &&
                ((Icon)pause.Content).Kind == "play" && !File.Exists(path) &&
                !(bool)typeof(MainWindow).GetMethod("CanApplyUpdate", Private)!.Invoke(window, null)!,
                "Pause retains real progress, shows continue and keeps cancellation available");
            App.ApplyTheme("Light");
            await Capture(window, "download-paused-light", folder, check);

            fixture.Finish();
            Click(pause);
            await Until(() => !vm.Running);
            check(await Network.Valid(path, file) && fixture.Requests.Any(request => request.From == DownloadFixture.PauseAt) &&
                vm.Progress == 100 && vm.ProgressTitle.StartsWith("下载完成") && !pause.IsEnabled && !cancel.IsEnabled &&
                !speed.IsVisible && !eta.IsVisible,
                "Continue resumes the same file, finishes the task and clears its transfer controls");
        }
        finally
        {
            if (vm.Running)
            {
                Click(cancel);
                await Until(() => !vm.Running);
            }
            App.ApplyTheme("Dark");
            window.Close();
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task Until(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!ready()) await Task.Delay(20, timeout.Token);
    }

    private static async Task Capture(MainWindow window, string name, string folder, Action<bool, string> check)
    {
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        var bar = (Grid)window.FindName("TransferBar");
        var items = new FrameworkElement[]
        {
            (TextBlock)window.FindName("DownloadRateText"), (TextBlock)window.FindName("DownloadEtaText"),
            (Button)window.FindName("PauseDownloadButton"), (Button)window.FindName("CancelTaskButton")
        };
        var right = 0d;
        foreach (var item in items)
        {
            var slot = item.TransformToAncestor(bar).TransformBounds(new Rect(item.RenderSize));
            check(slot.Left >= right - 0.1 && slot.Right <= bar.ActualWidth + 0.1 && slot.Top >= 0 &&
                slot.Bottom <= bar.ActualHeight + 0.1 && item.IsVisible,
                $"{name}: {item.Name} fits inside the transfer bar");
            if (item is TextBlock text)
            {
                var formatted = new FormattedText(text.Text, System.Globalization.CultureInfo.CurrentUICulture,
                    text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
                    text.FontSize, text.Foreground, VisualTreeHelper.GetDpi(text).PixelsPerDip);
                check(formatted.Width <= item.ActualWidth + 0.5, $"{name}: {item.Name} fits its column");
            }
            right = slot.Right;
        }
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(output);
    }
}
