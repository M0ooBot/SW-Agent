#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ModelContextProtocol.Protocol;
using SwAgent.Bridge.Mcp;
using SwAgent.Bridge.Tests.Mcp;
using SwAgent.Bridge.Tests.Support;
using SwAgent.Bridge.Tray;
using SwAgent.Core;
using SwAgent.EndToEnd.Tests.Support;
using SwAgent.Tests.Shared;
using Xunit;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace SwAgent.Bridge.Tests.Tray;

public sealed class ExtensionsWorkflowTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private const string Routed = "echo_path";
    private const string Changed = NotificationMethods.ToolListChangedNotification;

    [Fact]
    public void Native_confirmation_without_a_decline_button_unwinds_its_test_sta()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SWAGENT_TRAY_LIVE") == "1",
            "Set SWAGENT_TRAY_LIVE=1 to display the isolated test windows.");
        using var fixture = new TempFolder();
        WriteApprovalRenderTests.RunSta(() =>
        {
            var window = new ExtensionsWindow(new ExtensionManagement(fixture.Path, (_, _) => Task.CompletedTask));
            window.Show();
            try
            {
                Assert.Equal(Confirmation.Obstructed, AnswerOwnedConfirmation(window, () =>
                    System.Windows.MessageBox.Show(window, "There is no No button.",
                        "Obstructed fixture confirmation", MessageBoxButton.OK), TimeSpan.FromMilliseconds(150)));
            }
            finally { window.Close(); }
        }, TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task Real_tray_workflow_updates_two_installed_shims_without_cad()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SWAGENT_TRAY_LIVE") == "1",
            "Set SWAGENT_TRAY_LIVE=1 to display an isolated tray and WPF extension windows.");
        var instance = FakeWorkers.NewInstance();
        var data = DataRoot.ForCurrentUser(instance);
        Assert.False(Directory.Exists(data.Root));
        using var fixture = new TempFolder();
        ExtensionRoutingTests.Install(fixture.Path);
        await using var feed = FakeKnowledgeFeed.Start(ExtensionInstallTests.Repository);
        using var http = new HttpClient(new ExtensionInstallTests.LoopbackGitHub(feed.Url));
        feed.Latest = Release("1.0.0");
        try
        {
            await using var bridge = await BridgeUnderTest.StartAsync(new BridgeSetup
            {
                ExistingDataRoot = data, Instance = instance, IncludeTestSleep = false, InstallPackage = false,
                AllowedOnly = [], ExtensionFeed = http,
            });
            Assert.Null(bridge.Host.Supervisor.Snapshot().Attached);
            await using var first = ShimClient.Start(instance);
            await using var second = ShimClient.Start(instance);
            ShimClient[] shims = [first, second];
            foreach (var shim in shims)
            {
                await shim.InitializeAsync();
                Assert.False((await shim.CallAsync("sw_status")).IsError);
                await shim.WaitForAsync(_ => Notifications(shim) > 0, Wait, "the shim's initial connect notification");
                Assert.DoesNotContain(ExtensionCatalog.OpenTool, await Names(shim));
            }
            WriteApprovalRenderTests.RunSta(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var frame = new DispatcherFrame();
                var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dispatcher.BeginInvoke(new Action(async () =>
                {
                    try
                    {
                        await DriveAsync(bridge, instance, shims, () => feed.Latest = Release("1.1.0"));
                        complete.SetResult();
                    }
#pragma warning disable CA1031 // Report failures on the test awaiting this dispatcher.
                    catch (Exception error) { complete.SetException(error); }
#pragma warning restore CA1031
                    finally { frame.Continue = false; }
                }));
                Dispatcher.PushFrame(frame);
                complete.Task.GetAwaiter().GetResult();
            }, TimeSpan.FromSeconds(120));
            Assert.All(feed.Requests, request => Assert.Equal(200, request.Status));
            Assert.Null(bridge.Host.Supervisor.Snapshot().Attached);
        }
        finally
        {
            var isolated = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SwAgentData-" + instance);
            Assert.Equal(Path.GetFullPath(isolated), Path.GetFullPath(data.Root), ignoreCase: true);
            if (Directory.Exists(isolated))
                Directory.Delete(isolated, recursive: true);
        }

        FeedRelease Release(string version) => ExtensionInstallTests.Release(version,
            ExtensionInstallTests.RoutableZip(fixture.Path, version));
    }

    private static async Task DriveAsync(BridgeUnderTest bridge, string instance, ShimClient[] shims, Action offerUpdate)
    {
        using var tray = new TrayIcon(bridge.Host, instance, () => { }, bridge.Log);
        var menu = tray.NotifyIcon.ContextMenuStrip!;
        Assert.StartsWith($"SW-Agent ({instance}): ", menu.Items[0].Text, StringComparison.Ordinal);
        menu.Items.Cast<System.Windows.Forms.ToolStripItem>().Single(item => item.Text == "Extensions…").PerformClick();
        var window = Assert.Single(Shown<ExtensionsWindow>());
        try
        {
            Field<TextBox>(window, "ReleaseUrl").Text = ExtensionInstallTests.Source;
            var none = Counts();
            Click(ButtonWithText(window, "Verify release"));
            var install = await OneReviewAsync();
            await ConfirmAsync(install, "Install Echo 1.0.0?");
            await Settled("Extension installed.");
            AssertVersion("1.0.0");
            await Mutated(none, enabled: true);
            await OpenBoth();

            var beforeDisable = Counts();
            SetChecked(window, "EnabledSwitch", false);
            await Settled("Extension disabled.");
            await Mutated(beforeDisable, enabled: false);
            foreach (var shim in shims)
                Assert.Equal("extension_disabled", (string?)(await shim.CallAsync(Routed)).Result["error"]?["code"]);

            var beforeEnable = Counts();
            SetChecked(window, "EnabledSwitch", true);
            await Settled("Extension enabled.");
            await Mutated(beforeEnable, enabled: true);
            await OpenBoth();

            var beforeDecline = Counts();
            offerUpdate();
            Click(Field<Button>(window, "Update"));
            var declined = await OneReviewAsync();
            Assert.Equal("Update Echo from 1.0.0 to 1.1.0?", Field<TextBlock>(declined, "Heading").Text);
            Click(ButtonWithText(declined, "Cancel"));
            await Settled("Confirmation declined.");
            AssertVersion("1.0.0");
            Assert.Equal(beforeDecline, Counts());
            await AssertBothCanRoute();

            var beforeUpdate = Counts();
            Click(Field<Button>(window, "Update"));
            await ConfirmAsync(await OneReviewAsync(), "Update Echo from 1.0.0 to 1.1.0?");
            await Settled("Extension updated.");
            AssertVersion("1.1.0");
            await Mutated(beforeUpdate, enabled: true);
            await OpenBoth();

            var beforeRollback = Counts();
            Click(Field<Button>(window, "Rollback"));
            await Settled("Previous extension version restored.");
            AssertVersion("1.0.0");
            await Mutated(beforeRollback, enabled: true);
            await OpenBoth();

            var sentinel = Path.Combine(bridge.DataRoot.Root, "extension-data", "echo", "retain.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
            await File.WriteAllTextAsync(sentinel, "tray fixture", TestContext.Current.CancellationToken);
            var beforeRemove = Counts();
            var unexpectedAnswer = MessageBoxResult.None;
            Assert.Equal(Confirmation.Declined, AnswerOwnedConfirmation(window, () =>
                unexpectedAnswer = System.Windows.MessageBox.Show(window, "Exercise the test driver's timeout.",
                    "Unexpected fixture caption", MessageBoxButton.YesNo), TimeSpan.FromMilliseconds(150)));
            Assert.Equal(MessageBoxResult.No, unexpectedAnswer);
            ClickRemove(window);
            await Settled("Extension removed.");
            await Mutated(beforeRemove, enabled: false);
            Assert.Empty(bridge.Host.ExtensionManagement.Read().Extensions);
            Assert.Empty(Field<ListBox>(window, "Installed").Items);
            Assert.Equal("tray fixture", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
        }
        finally
        {
            window.Close();
            foreach (var review in Shown<ExtensionReviewWindow>())
                review.Close();
        }

        int[] Counts() => [.. shims.Select(Notifications)];

        async Task Settled(string expected)
        {
            await UntilAsync(() => Field<TextBlock>(window, "Status").Text == expected &&
                Field<FrameworkElement>(window, "InstallControls").IsEnabled,
                () => $"Expected '{expected}', got '{Field<TextBlock>(window, "Status").Text}'.");
        }

        void AssertVersion(string version)
        {
            Assert.Equal(version, Assert.Single(bridge.Host.ExtensionManagement.Read().Extensions).Version);
            var installed = Field<ListBox>(window, "Installed");
            installed.UpdateLayout();
            var row = Assert.IsAssignableFrom<DependencyObject>(installed.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Equal($"Echo {version}", Assert.Single(Children(row).OfType<TextBlock>()).Text);
        }

        async Task Mutated(int[] before, bool enabled)
        {
            for (var index = 0; index < shims.Length; index++)
            {
                var shim = shims[index];
                var count = before[index];
                await shim.WaitForAsync(_ => Notifications(shim) > count, Wait, "the tray mutation's list_changed");
                var tools = await Names(shim);
                Assert.Equal(enabled, tools.Contains(ExtensionCatalog.OpenTool, StringComparer.Ordinal));
                Assert.DoesNotContain(Routed, tools);
            }
        }

        async Task OpenBoth()
        {
            foreach (var shim in shims)
            {
                var before = Notifications(shim);
                var (result, isError) = await shim.CallAsync(ExtensionCatalog.OpenTool, new JsonObject { ["name"] = "echo" });
                Assert.False(isError, result.ToJsonString());
                await shim.WaitForAsync(_ => Notifications(shim) > before, Wait, "the shim's open notification");
            }
            await AssertBothCanRoute();
        }

        async Task AssertBothCanRoute()
        {
            foreach (var shim in shims)
            {
                Assert.Contains(Routed, await Names(shim));
                var (result, isError) = await shim.CallAsync(Routed, new JsonObject { ["path"] = @"C:\work" });
                Assert.False(isError, result.ToJsonString());
            }
        }
    }

    private static async Task<ExtensionReviewWindow> OneReviewAsync()
    {
        await UntilAsync(() => Shown<ExtensionReviewWindow>().Length != 0, () => "The extension review did not open.");
        return Assert.Single(Shown<ExtensionReviewWindow>());
    }

    private static async Task ConfirmAsync(ExtensionReviewWindow review, string heading)
    {
        Assert.Equal(heading, Field<TextBlock>(review, "Heading").Text);
        var details = Field<TextBox>(review, "Details");
        var confirm = Field<Button>(review, "Confirm");
        var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(review));
        Assert.NotEqual(IntPtr.Zero, source.Handle);
        Assert.False(confirm.IsEnabled);
        AssertKeysBlocked();
        await UntilAsync(() => confirm.IsEnabled, () => "The extension review button did not arm.");
        AssertKeysBlocked();
        Click(confirm);
        Assert.True(review.Approved);

        void AssertKeysBlocked()
        {
            foreach (var key in new[] { Key.Enter, Key.Space })
            {
                var input = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                {
                    RoutedEvent = Keyboard.PreviewKeyDownEvent,
                };
                details.RaiseEvent(input);
                Assert.True(input.Handled);
                Assert.True(review.IsVisible);
                Assert.False(review.Approved);
            }
        }
    }

    private static void ClickRemove(ExtensionsWindow window)
    {
        var confirmation = AnswerOwnedConfirmation(window, () => Click(ButtonWithText(window, "Remove…")), Wait);
        Assert.Equal(Confirmation.Accepted, confirmation);
    }

    private static Confirmation AnswerOwnedConfirmation(ExtensionsWindow window, Action show, TimeSpan timeout)
    {
        const uint ownerWindow = 4; // GW_OWNER
        const uint buttonClick = 0x00F5; // BM_CLICK
        const int yes = 6;
        const int no = 7;
        var owner = Assert.IsType<HwndSource>(PresentationSource.FromVisual(window)).Handle;
        var thread = GetCurrentThreadId();
        var existing = ThreadWindows(thread).ToHashSet();
        var response = Confirmation.Obstructed;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        var elapsed = Stopwatch.StartNew();
        timer.Tick += (_, _) =>
        {
            var dialogs = ThreadWindows(thread).Where(dialog => !existing.Contains(dialog) &&
                GetWindowThreadProcessId(dialog, out var process) == thread && process == Environment.ProcessId &&
                GetWindow(dialog, ownerWindow) == owner && IsWindowVisible(dialog) && WindowText(dialog, GetClassName) == "#32770")
                .Take(2).ToArray();
            var expired = elapsed.Elapsed >= timeout;
            if (response == Confirmation.Obstructed && dialogs is [var exact])
            {
                var accept = !expired && WindowText(exact, GetWindowText) == "SW-Agent · Remove extension";
                if (accept || expired)
                {
                    var button = GetDlgItem(exact, accept ? yes : no);
                    if (button != IntPtr.Zero && GetParent(button) == exact && IsWindowVisible(button) &&
                        WindowText(button, GetClassName) == "Button")
                    {
                        response = accept ? Confirmation.Accepted : Confirmation.Declined;
                        _ = SendMessage(button, buttonClick, IntPtr.Zero, IntPtr.Zero);
                    }
                }
            }
            if (elapsed.Elapsed >= timeout + TimeSpan.FromSeconds(2))
            {
                // Never click an ambiguous dialog. Unwind only this disposable test STA's modal loop.
                response = Confirmation.Obstructed;
                timer.Stop();
                PostQuitMessage(0);
            }
        };
        timer.Start();
        try { show(); }
        finally { timer.Stop(); }
        return response;
    }

    private enum Confirmation { Obstructed, Accepted, Declined }

    private static List<IntPtr> ThreadWindows(uint thread)
    {
        var windows = new List<IntPtr>();
        EnumThreadWindows(thread, (window, _) =>
        {
            windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static string WindowText(IntPtr window, Func<IntPtr, char[], int, int> read)
    {
        var text = new char[64];
        return new string(text, 0, read(window, text, text.Length));
    }

    private static void SetChecked(Window window, string name, bool value)
    {
        var field = Field<CheckBox>(window, name);
        Assert.NotEqual(value, field.IsChecked);
        field.IsChecked = value;
        Click(field);
    }

    private static void Click(ButtonBase button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static Button ButtonWithText(DependencyObject root, string text) =>
        Assert.Single(Children(root).OfType<Button>(), button => Equals(button.Content, text));

    private static IEnumerable<DependencyObject> Children(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Children(child))
                yield return descendant;
        }
    }

    private static T Field<T>(Window window, string name) where T : class =>
        Assert.IsAssignableFrom<T>(window.FindName(name));

    private static T[] Shown<T>() where T : Window =>
        [.. PresentationSource.CurrentSources.OfType<HwndSource>().Select(source => source.RootVisual)
            .OfType<T>().Where(window => window.CheckAccess() && window.IsVisible)];

    private static int Notifications(ShimClient shim) => shim.Notifications.Count(name => name == Changed);

    private static async Task<string[]> Names(ShimClient shim)
    {
        var result = await shim.RequestAsync("tools/list", new JsonObject(), Wait);
        return [.. result["result"]!["tools"]!.AsArray().Select(tool => tool!["name"]!.GetValue<string>())];
    }

    private static async Task UntilAsync(Func<bool> ready, Func<string> message)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(Wait);
        while (!ready() && !deadline.IsCancellationRequested)
        {
            try { await Task.Delay(25, deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { break; }
        }
        Assert.True(ready(), message());
    }

    private delegate bool EnumWindow(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumThreadWindows(uint thread, EnumWindow callback, IntPtr parameter);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, [Out] char[] title, int length);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, [Out] char[] name, int length);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr window, int item);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);
}
#endif
