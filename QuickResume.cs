using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using Microsoft.Win32;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Runtime.Versioning.TargetFramework(
    ".NETFramework,Version=v4.7.2", FrameworkDisplayName = ".NET Framework 4.7.2")]

internal static class Program
{
#if QUICKRESUME_SMOKE_TEST
    private static long _childLines;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--smoke-child")
        {
            long value = 0;
            while (true)
            {
                Console.WriteLine(value++);
                Console.Out.Flush();
                Thread.Sleep(50);
            }
        }

        if (args.Length == 1 && args[0].StartsWith("--smoke-window", StringComparison.Ordinal))
        {
            DpiControl.InitializeProcessAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Form testWindow = new Form();
            int tick = 0;
            testWindow.Text = "Quick Resume Window Smoke Test 0";
            testWindow.StartPosition = FormStartPosition.Manual;
            testWindow.Location = new Point(50, 50);
            testWindow.Size = new Size(480, 320);
            System.Windows.Forms.Timer titleTimer = new System.Windows.Forms.Timer();
            titleTimer.Interval = 100;
            titleTimer.Tick += delegate { testWindow.Text = "Quick Resume Window Smoke Test " + (++tick); };
            testWindow.FormClosed += delegate { titleTimer.Dispose(); };
            testWindow.Shown += delegate { titleTimer.Start(); };
            if (args[0] == "--smoke-window-minimized")
                testWindow.WindowState = FormWindowState.Minimized;
            else if (args[0] == "--smoke-window-maximized")
                testWindow.WindowState = FormWindowState.Maximized;
            Application.Run(testWindow);
            return 0;
        }

        if (args.Length == 1 && args[0] == "--smoke-background-loop")
            return RunBackgroundApplicationLoopProbe();

        DpiControl.InitializeProcessAwareness();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        return RunSmokeTest();
    }

    private static int RunSmokeTest()
    {
        Process child = null;
        Process windowProcess = null;
        Process backgroundProcess = null;
        IntPtr processHandle = IntPtr.Zero;
        bool suspended = false;
        try
        {
            VerifyNvidiaOverlayFiltering();
            VerifyEmbeddedApplicationIcon();
            VerifyStartupConfiguration();
            RunBackgroundVisibilitySmokeTest();

            ProcessStartInfo backgroundInfo = new ProcessStartInfo(
                Assembly.GetExecutingAssembly().Location, "--smoke-background-loop");
            backgroundInfo.UseShellExecute = false;
            backgroundInfo.CreateNoWindow = true;
            backgroundProcess = Process.Start(backgroundInfo);
            if (!backgroundProcess.WaitForExit(5000))
                throw new InvalidOperationException("The hidden background startup message loop did not exit.");
            if (backgroundProcess.ExitCode != 0)
                throw new InvalidOperationException("The hidden background startup message loop showed a window or entered the taskbar.");
            Console.WriteLine("PASS: Application.Run keeps --background hidden and its tray/message loop alive.");

            int awareness = DpiControl.GetProcessAwareness();
            if (awareness != 2 && awareness != 1)
                throw new InvalidOperationException("The process is not DPI aware (expected Per-Monitor or System awareness).");
            Console.WriteLine("PASS: Windows process DPI awareness is " +
                (awareness == 2 ? "Per-Monitor" : "System") + ".");

            ProcessStartInfo childInfo = new ProcessStartInfo(
                Assembly.GetExecutingAssembly().Location, "--smoke-child");
            childInfo.UseShellExecute = false;
            childInfo.CreateNoWindow = true;
            childInfo.RedirectStandardOutput = true;
            child = Process.Start(childInfo);
            child.OutputDataReceived += delegate(object sender, DataReceivedEventArgs eventArgs)
            {
                long ignored;
                if (eventArgs.Data != null && Int64.TryParse(eventArgs.Data, out ignored))
                    Interlocked.Increment(ref _childLines);
            };
            child.BeginOutputReadLine();

            if (!WaitForLines(5, 5000))
                throw new InvalidOperationException("The test child did not start producing output.");

            processHandle = ProcessControl.OpenForSuspension(child.Id);
            int status = ProcessControl.Suspend(processHandle);
            if (status != 0)
                throw new InvalidOperationException(ProcessControl.DescribeNtStatus("NtSuspendProcess", status));
            suspended = true;

            Thread.Sleep(500);
            long pausedCount = Interlocked.Read(ref _childLines);
            Thread.Sleep(500);
            if (Interlocked.Read(ref _childLines) != pausedCount)
                throw new InvalidOperationException("The child continued running while suspended.");

            status = ProcessControl.Resume(processHandle);
            if (status != 0)
                throw new InvalidOperationException(ProcessControl.DescribeNtStatus("NtResumeProcess", status));
            suspended = false;

            if (!WaitForLines(pausedCount + 3, 5000))
                throw new InvalidOperationException("The child did not continue after it was resumed.");
            Console.WriteLine("PASS: a child process stopped and continued using the configured Windows process API.");

            ProcessStartInfo windowInfo = new ProcessStartInfo(
                Assembly.GetExecutingAssembly().Location, "--smoke-window");
            windowProcess = Process.Start(windowInfo);
            IntPtr windowHandle = WaitForWindow(windowProcess, 5000);
            if (windowHandle == IntPtr.Zero)
                throw new InvalidOperationException("The window smoke-test process did not create its main window.");

            WindowSnapshot snapshot = WindowControl.Capture(windowHandle, windowProcess.Id);
            if (!snapshot.WasVisible)
                throw new InvalidOperationException("The window smoke-test window was not initially visible.");

            WindowControl.Hide(snapshot, windowProcess.Id);
            if (WindowControl.IsWindowVisible(windowHandle))
                throw new InvalidOperationException("The game window remained visible after hiding.");

            WindowRestoreResult restoreResult = WindowControl.Restore(snapshot, windowProcess.Id);
            if (restoreResult != WindowRestoreResult.Restored || !WindowControl.IsWindowVisible(windowHandle))
                throw new InvalidOperationException("The original game window was not restored.");
            Console.WriteLine("PASS: a visible window was hidden and restored to its original placement.");

            RunWindowPlacementSmokeTest("--smoke-window-minimized", true);
            RunWindowPlacementSmokeTest("--smoke-window-maximized", false);
            RunTrayMenuSmokeTest(windowProcess, windowHandle);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("FAIL: " + exception.Message);
            return 1;
        }
        finally
        {
            if (processHandle != IntPtr.Zero)
            {
                if (suspended)
                    ProcessControl.Resume(processHandle);
                ProcessControl.Close(processHandle);
            }

            StopProcess(child);
            StopProcess(windowProcess);
            StopProcess(backgroundProcess);
        }
    }

    private static IntPtr WaitForWindow(Process process, int timeoutMilliseconds)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero)
                    return process.MainWindowHandle;
                if (process.HasExited)
                    return IntPtr.Zero;
            }
            catch (InvalidOperationException)
            {
                return IntPtr.Zero;
            }
            Thread.Sleep(50);
        }
        return IntPtr.Zero;
    }

    private static void VerifyEmbeddedApplicationIcon()
    {
        string iconAssetPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "QuickResume.ico");
        if (!File.Exists(iconAssetPath))
            throw new FileNotFoundException("The multi-size icon asset is missing.", iconAssetPath);

        byte[] iconAsset = File.ReadAllBytes(iconAssetPath);
        if (iconAsset.Length < 6 || BitConverter.ToUInt16(iconAsset, 0) != 0 ||
            BitConverter.ToUInt16(iconAsset, 2) != 1)
            throw new InvalidOperationException("QuickResume.ico is not a valid Windows icon file.");

        int imageCount = BitConverter.ToUInt16(iconAsset, 4);
        HashSet<int> sizes = new HashSet<int>();
        for (int i = 0; i < imageCount; i++)
        {
            int entryOffset = 6 + i * 16;
            if (entryOffset + 16 > iconAsset.Length)
                throw new InvalidOperationException("QuickResume.ico has a truncated image directory.");
            int width = iconAsset[entryOffset] == 0 ? 256 : iconAsset[entryOffset];
            int height = iconAsset[entryOffset + 1] == 0 ? 256 : iconAsset[entryOffset + 1];
            if (width == height)
                sizes.Add(width);
        }

        int[] requiredSizes = new int[] { 16, 20, 24, 32, 48, 64 };
        foreach (int requiredSize in requiredSizes)
        {
            if (!sizes.Contains(requiredSize))
                throw new InvalidOperationException("QuickResume.ico is missing its " + requiredSize + "-pixel image.");
        }

        string executablePath = Environment.GetEnvironmentVariable("QUICKRESUME_SMOKE_APP");
        if (String.IsNullOrEmpty(executablePath))
            executablePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "QuickResume.exe");
        if (!File.Exists(executablePath))
            throw new FileNotFoundException("The built application executable is missing.", executablePath);

        using (Icon icon = Icon.ExtractAssociatedIcon(executablePath))
        {
            if (icon == null)
                throw new InvalidOperationException("Windows could not extract an icon from QuickResume.exe.");

            using (Bitmap bitmap = icon.ToBitmap())
            {
                int mintPixels = 0;
                for (int y = 0; y < bitmap.Height; y++)
                {
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        Color pixel = bitmap.GetPixel(x, y);
                        if (pixel.G > 150 && pixel.G > pixel.R + 35 && pixel.G > pixel.B - 20)
                            mintPixels++;
                    }
                }

                if (bitmap.Width < 16 || bitmap.Height < 16 || mintPixels < 8)
                    throw new InvalidOperationException(
                        "QuickResume.exe does not contain the expected custom mint-accent application icon.");
            }
        }

        Console.WriteLine("PASS: QuickResume.ico contains all required sizes and QuickResume.exe exposes its embedded custom icon.");
    }

    private static void VerifyNvidiaOverlayFiltering()
    {
        if (!QuickResumeForm.IsNvidiaOverlay("NVIDIA Overlay", "Other Window") ||
            !QuickResumeForm.IsNvidiaOverlay("nvidia overlay", String.Empty) ||
            !QuickResumeForm.IsNvidiaOverlay("NVIDIA App", "nViDiA GeFoRcE oVeRlAy"))
            throw new InvalidOperationException("The exact NVIDIA Overlay process/window filters are not applied.");

        if (QuickResumeForm.IsNvidiaOverlay("NVIDIA App", "NVIDIA App") ||
            QuickResumeForm.IsNvidiaOverlay("NVIDIA Container", "NVIDIA Container") ||
            QuickResumeForm.IsNvidiaOverlay("NVIDIA Share", "NVIDIA GeForce Experience"))
            throw new InvalidOperationException("The NVIDIA Overlay filter incorrectly hides another NVIDIA process.");

        Console.WriteLine("PASS: only NVIDIA Overlay process/title variants are excluded; other NVIDIA processes remain eligible.");
    }

    private static void VerifyStartupConfiguration()
    {
        string executablePath = @"C:\Program Files\Quick Resume\QuickResume.exe";
        string expectedCommand = "\"" + executablePath + "\" --background";
        if (StartupCommandLine.BuildRunCommand(executablePath) != expectedCommand ||
            !StartupCommandLine.IsBackground(new string[] { "--background" }) ||
            !StartupCommandLine.IsBackground(new string[] { "--BACKGROUND" }) ||
            StartupCommandLine.IsBackground(new string[0]))
            throw new InvalidOperationException("Startup command quoting or background argument parsing failed.");

        MemoryStartupPersistence persistence = new MemoryStartupPersistence();
        StartupManager manager = new StartupManager(persistence, executablePath);
        manager.ConfigureOnLaunch(true);
        if (manager.Preference != StartupPreference.Unconfigured || persistence.RunCommand != null)
            throw new InvalidOperationException("A background launch must not configure the real startup preference.");

        manager.ConfigureOnLaunch(false);
        if (manager.Preference != StartupPreference.Enabled || persistence.RunCommand != expectedCommand)
            throw new InvalidOperationException("A first normal launch did not enable the quoted background startup command.");

        manager.SetEnabled(false);
        if (manager.Preference != StartupPreference.Disabled || persistence.RunCommand != null)
            throw new InvalidOperationException("Disabling startup did not persist the opt-out state and remove its Run value.");

        manager.ConfigureOnLaunch(false);
        if (manager.Preference != StartupPreference.Disabled || persistence.RunCommand != null)
            throw new InvalidOperationException("A normal relaunch overrode the persisted startup opt-out.");

        manager.SetEnabled(true);
        if (manager.Preference != StartupPreference.Enabled || persistence.RunCommand != expectedCommand)
            throw new InvalidOperationException("Re-enabling startup did not restore the quoted Run command.");

        Console.WriteLine("PASS: startup quoting, background parsing, first-run enable, opt-out, and re-enable logic.");
    }

    private static void RunBackgroundVisibilitySmokeTest()
    {
        MemoryStartupPersistence persistence = new MemoryStartupPersistence();
        StartupManager fakeManager = new StartupManager(
            persistence, @"C:\Program Files\Quick Resume\QuickResume.exe");
        fakeManager.ConfigureOnLaunch(false);
        QuickResumeForm form = new QuickResumeForm(true, fakeManager, null);
        try
        {
            form.Show();
            Application.DoEvents();
            if (form.Visible || form.ShowInTaskbar)
                throw new InvalidOperationException("--background displayed a window or added it to the taskbar.");
            NotifyIcon trayIcon = (NotifyIcon)typeof(QuickResumeForm)
                .GetField("_trayIcon", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            if (!trayIcon.Visible)
                throw new InvalidOperationException("--background did not show the system-tray icon.");

            ContextMenuStrip menu = (ContextMenuStrip)typeof(QuickResumeForm)
                .GetField("_trayMenu", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            typeof(QuickResumeForm).GetMethod(
                "RebuildTrayMenu", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
            ToolStripMenuItem startupItem = FindStartupMenuItem(menu);
            if (startupItem == null || !startupItem.Checked)
                throw new InvalidOperationException("The tray menu does not reflect enabled login startup.");

            startupItem.PerformClick();
            if (fakeManager.Preference != StartupPreference.Disabled || persistence.RunCommand != null)
                throw new InvalidOperationException("The tray menu could not disable login startup.");
            typeof(QuickResumeForm).GetMethod(
                "RebuildTrayMenu", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
            startupItem = FindStartupMenuItem(menu);
            if (startupItem == null || startupItem.Checked)
                throw new InvalidOperationException("The tray menu does not reflect the disabled login-startup state.");

            startupItem.PerformClick();
            if (fakeManager.Preference != StartupPreference.Enabled || persistence.RunCommand == null)
                throw new InvalidOperationException("The tray menu could not re-enable login startup.");

            typeof(QuickResumeForm).GetMethod(
                "ShowMainWindow", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
            Application.DoEvents();
            if (!form.Visible || !form.ShowInTaskbar)
                throw new InvalidOperationException("The hidden background window could not be opened from the tray.");

            Console.WriteLine("PASS: --background hides the window; tray startup toggle reflects and changes fake persisted state.");
        }
        finally
        {
            typeof(QuickResumeForm).GetField(
                "_exitRequested", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, true);
            form.Close();
            form.Dispose();
        }
    }

    private static int RunBackgroundApplicationLoopProbe()
    {
        DpiControl.InitializeProcessAwareness();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        StartupManager fakeManager = new StartupManager(
            new MemoryStartupPersistence(), @"C:\Program Files\Quick Resume\QuickResume.exe");
        fakeManager.ConfigureOnLaunch(false);
        QuickResumeForm form = new QuickResumeForm(true, fakeManager, null);
        bool stayedHiddenInMessageLoop = false;
        if (form.Handle == IntPtr.Zero)
            throw new InvalidOperationException("The background-startup probe did not create its notification host window.");
        using (System.Threading.Timer watchdog = new System.Threading.Timer(delegate
        {
            try
            {
                form.BeginInvoke(new MethodInvoker(delegate
                {
                    stayedHiddenInMessageLoop = !form.Visible && !form.ShowInTaskbar;
                    typeof(QuickResumeForm).GetField(
                        "_exitRequested", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, true);
                    form.Close();
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }, null, 500, Timeout.Infinite))
        {
            Application.Run(form);
        }

        form.Dispose();
        return stayedHiddenInMessageLoop ? 0 : 1;
    }

    private static ToolStripMenuItem FindStartupMenuItem(ContextMenuStrip menu)
    {
        foreach (ToolStripItem item in menu.Items)
        {
            ToolStripMenuItem menuItem = item as ToolStripMenuItem;
            if (menuItem != null && menuItem.Text == "登入 Windows 後在背景啟動")
                return menuItem;
        }
        return null;
    }

    private sealed class MemoryStartupPersistence : IStartupPersistence
    {
        public StartupPreference Preference;
        public string RunCommand;

        public StartupPreference ReadPreference()
        {
            return Preference;
        }

        public string ReadRunCommand()
        {
            return RunCommand;
        }

        public void WriteRunCommand(string command)
        {
            RunCommand = command;
        }

        public void DeleteRunCommand()
        {
            RunCommand = null;
        }

        public void WritePreference(StartupPreference preference)
        {
            Preference = preference;
        }
    }

    private static void VerifyDpiScaleFactors()
    {
        int[] dpis = new int[] { 96, 120, 144, 192 };
        int[][] expected = new int[][]
        {
            new int[] { 780, 560, 48, 54, 116 },
            new int[] { 975, 700, 60, 68, 145 },
            new int[] { 1170, 840, 72, 81, 174 },
            new int[] { 1560, 1120, 96, 108, 232 }
        };
        for (int i = 0; i < dpis.Length; i++)
        {
            Size client = QuickResumeForm.ScaleLogicalSize(new Size(780, 560), dpis[i]);
            if (client.Width != expected[i][0] || client.Height != expected[i][1] ||
                QuickResumeForm.ScaleLogical(48, dpis[i]) != expected[i][2] ||
                QuickResumeForm.ScaleLogical(54, dpis[i]) != expected[i][3] ||
                QuickResumeForm.ScaleLogical(116, dpis[i]) != expected[i][4])
                throw new InvalidOperationException("The manual DPI layout does not scale consistently at " +
                    dpis[i] + " DPI.");
        }
        Console.WriteLine("PASS: logical layout dimensions are consistent at 100%, 125%, 150%, and 200% DPI.");
    }

    private static void RunTrayMenuSmokeTest(Process childProcess, IntPtr childWindow)
    {
        QuickResumeForm form = null;
        try
        {
            form = new QuickResumeForm();
            if (form.AutoScaleMode != AutoScaleMode.None ||
                QuickResumeForm.DesignDpi != 96F)
                throw new InvalidOperationException(
                    "The main window is not configured for the single manual 96-DPI layout path.");
            form.Show();
            Application.DoEvents();
            if (!form.Visible || !form.ShowInTaskbar)
                throw new InvalidOperationException("A normal launch did not show its main window in the taskbar.");
            int windowDpi = WindowControl.GetDpiForWindow(form.Handle);
            Size expectedClientSize = QuickResumeForm.ScaleLogicalSize(new Size(780, 560), windowDpi);
            if (Math.Abs(form.ClientSize.Width - expectedClientSize.Width) > 2 ||
                Math.Abs(form.ClientSize.Height - expectedClientSize.Height) > 2)
                throw new InvalidOperationException(
                    "The main window does not match the current monitor DPI. Device=" +
                    windowDpi + ", client=" + form.ClientSize.Width + "x" + form.ClientSize.Height +
                    ", expected=" + expectedClientSize.Width + "x" + expectedClientSize.Height + ".");

            Button refreshButton = (Button)typeof(QuickResumeForm)
                .GetField("_refreshButton", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            int refreshTextWidth = TextRenderer.MeasureText(refreshButton.Text, refreshButton.Font,
                Size.Empty, TextFormatFlags.NoPadding).Width;
            if (refreshButton.ClientSize.Width < refreshTextWidth + refreshButton.Padding.Horizontal + 2)
                throw new InvalidOperationException("The refresh button clips its label at " + windowDpi + " DPI.");

            Label titleLabel = (Label)typeof(QuickResumeForm)
                .GetField("_titleLabel", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            if (TextRenderer.MeasureText(titleLabel.Text, titleLabel.Font, Size.Empty,
                TextFormatFlags.NoPadding).Width > titleLabel.ClientSize.Width)
                throw new InvalidOperationException("The main title is clipped at " + windowDpi + " DPI.");

            ListView processList = (ListView)typeof(QuickResumeForm)
                .GetField("_processList", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            int headerWidth = form.GetProcessHeaderWidth();
            int totalColumnWidth = 0;
            foreach (ColumnHeader column in processList.Columns)
                totalColumnWidth += column.Width;
            if (Math.Abs(headerWidth - totalColumnWidth) > 2)
                throw new InvalidOperationException("The process-list columns leave a blank header strip at " +
                    windowDpi + " DPI. Header=" + headerWidth + ", columns=" + totalColumnWidth + ".");

            Label statusLabel = (Label)typeof(QuickResumeForm)
                .GetField("_statusLabel", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            Label noticeLabel = (Label)typeof(QuickResumeForm)
                .GetField("_noticeLabel", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            if (TextRenderer.MeasureText(statusLabel.Text, statusLabel.Font).Width > statusLabel.ClientSize.Width ||
                TextRenderer.MeasureText(noticeLabel.Text, noticeLabel.Font).Width > noticeLabel.ClientSize.Width)
                throw new InvalidOperationException("The status or compatibility hint is clipped at " + windowDpi + " DPI.");
            Console.WriteLine("PASS: manual DPI layout, refresh label, list-header fill, and status text fit at " +
                windowDpi + " DPI.");
            VerifyDpiScaleFactors();

            ContextMenuStrip menu = (ContextMenuStrip)typeof(QuickResumeForm)
                .GetField("_trayMenu", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            ShowTrayMenu(menu, form);
            ToolStripMenuItem suspendItem = FindMenuItem(menu,
                "Quick Resume Window Smoke Test", false);
            if (suspendItem == null)
                throw new InvalidOperationException("The tray menu did not list the visible test game process.");
            suspendItem.PerformClick();
            Application.DoEvents();

            if (WindowControl.IsWindowVisible(childWindow))
                throw new InvalidOperationException("Choosing a game from the tray did not hide its window.");
            string pausedTitle = WindowControl.GetWindowTitle(childWindow);
            Thread.Sleep(350);
            if (WindowControl.GetWindowTitle(childWindow) != pausedTitle)
                throw new InvalidOperationException("The test game's UI thread kept running after the tray pause action.");

            ShowTrayMenu(menu, form);
            ToolStripMenuItem resumeItem = FindMenuItem(menu,
                "Quick Resume Window Smoke Test", true);
            if (resumeItem == null)
                throw new InvalidOperationException("The tray menu did not offer to resume the paused test game.");
            resumeItem.PerformClick();
            Application.DoEvents();

            if (!WindowControl.IsWindowVisible(childWindow))
                throw new InvalidOperationException("The tray resume action did not restore the test game's window.");
            if (!WaitForTitleChange(childWindow, pausedTitle, 3000))
                throw new InvalidOperationException("The test game's UI thread did not continue after the tray resume action.");
            Console.WriteLine("PASS: the tray menu listed a visible process, paused it directly, then offered and completed resume.");
        }
        finally
        {
            if (form != null)
            {
                MethodInfo resume = typeof(QuickResumeForm).GetMethod(
                    "ResumeActiveGame", BindingFlags.Instance | BindingFlags.NonPublic);
                resume.Invoke(form, null);
                typeof(QuickResumeForm).GetField(
                    "_exitRequested", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, true);
                form.Close();
                form.Dispose();
            }

            if (childProcess != null && !childProcess.HasExited &&
                WindowControl.IsWindow(childWindow))
            {
                string finalTitle = WindowControl.GetWindowTitle(childWindow);
                if (!WaitForTitleChange(childWindow, finalTitle, 1000))
                    throw new InvalidOperationException("The test child remained suspended during cleanup.");
            }
        }
    }

    private static void RunWindowPlacementSmokeTest(string argument, bool expectMinimized)
    {
        Process child = null;
        try
        {
            ProcessStartInfo info = new ProcessStartInfo(
                Assembly.GetExecutingAssembly().Location, argument);
            child = Process.Start(info);
            IntPtr window = WaitForWindow(child, 5000);
            if (window == IntPtr.Zero)
                throw new InvalidOperationException("A " + argument + " test window did not appear.");

            WindowSnapshot original = WindowControl.Capture(window, child.Id);
            bool originalMinimized = WindowControl.IsMinimized(original.Placement.ShowCommand);
            bool originalMaximized = WindowControl.IsMaximized(original.Placement.ShowCommand);
            if (expectMinimized != originalMinimized || (!expectMinimized && !originalMaximized))
                throw new InvalidOperationException("A test window did not start in its expected placement.");

            WindowControl.Hide(original, child.Id);
            WindowRestoreResult result = WindowControl.Restore(original, child.Id);
            WindowPlacement restored = WindowControl.Capture(window, child.Id).Placement;
            if (result != WindowRestoreResult.Restored ||
                expectMinimized != WindowControl.IsMinimized(restored.ShowCommand) ||
                (!expectMinimized && !WindowControl.IsMaximized(restored.ShowCommand)))
                throw new InvalidOperationException("The " + (expectMinimized ? "minimized" : "maximized") +
                    " window did not return to its original state.");

            Console.WriteLine("PASS: a " + (expectMinimized ? "minimized" : "maximized") +
                " window returned to its original placement.");
        }
        finally
        {
            StopProcess(child);
        }
    }

    private static void ShowTrayMenu(ContextMenuStrip menu, Form owner)
    {
        if (menu.Visible)
            menu.Close();
        menu.Show(owner, new Point(12, 12));
        Application.DoEvents();
    }

    private static ToolStripMenuItem FindMenuItem(ContextMenuStrip menu, string titlePrefix, bool resume)
    {
        string prefix = resume ? "繼續 " : String.Empty;
        foreach (ToolStripItem item in menu.Items)
        {
            ToolStripMenuItem menuItem = item as ToolStripMenuItem;
            if (menuItem != null && menuItem.Enabled &&
                menuItem.Text.StartsWith(prefix + titlePrefix, StringComparison.Ordinal))
                return menuItem;
        }
        return null;
    }

    private static bool WaitForTitleChange(IntPtr windowHandle, string previousTitle, int timeoutMilliseconds)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (!WindowControl.IsWindow(windowHandle))
                return false;
            if (WindowControl.GetWindowTitle(windowHandle) != previousTitle)
                return true;
            Application.DoEvents();
            Thread.Sleep(50);
        }
        return false;
    }

    private static void StopProcess(Process process)
    {
        if (process == null)
            return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit(3000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
        process.Dispose();
    }

    private static bool WaitForLines(long required, int timeoutMilliseconds)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (Interlocked.Read(ref _childLines) >= required)
                return true;
            Thread.Sleep(25);
        }
        return Interlocked.Read(ref _childLines) >= required;
    }
#else
    [STAThread]
    private static void Main(string[] args)
    {
        DpiControl.InitializeProcessAwareness();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool background = StartupCommandLine.IsBackground(args);
        StartupManager startupManager = new StartupManager(
            new RegistryStartupPersistence(), Application.ExecutablePath);
        string startupError = null;
        try
        {
            startupManager.ConfigureOnLaunch(background);
        }
        catch (Exception exception)
        {
            startupError = exception.Message;
        }

        Application.Run(new QuickResumeForm(background, startupManager, startupError));
    }
#endif
}

internal enum StartupPreference
{
    Unconfigured = 0,
    Enabled = 1,
    Disabled = 2
}

internal interface IStartupPersistence
{
    StartupPreference ReadPreference();
    string ReadRunCommand();
    void WriteRunCommand(string command);
    void DeleteRunCommand();
    void WritePreference(StartupPreference preference);
}

internal static class StartupCommandLine
{
    public static bool IsBackground(string[] args)
    {
        if (args == null)
            return false;
        foreach (string argument in args)
        {
            if (String.Equals(argument, "--background", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string BuildRunCommand(string executablePath)
    {
        if (String.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("The executable path cannot be empty.", "executablePath");
        if (executablePath.IndexOf('"') >= 0)
            throw new ArgumentException("The executable path cannot contain a quote.", "executablePath");
        return "\"" + executablePath + "\" --background";
    }
}

internal sealed class StartupManager
{
    private readonly IStartupPersistence _persistence;
    private readonly string _runCommand;

    public StartupManager(IStartupPersistence persistence, string executablePath)
    {
        if (persistence == null)
            throw new ArgumentNullException("persistence");
        _persistence = persistence;
        _runCommand = StartupCommandLine.BuildRunCommand(executablePath);
        Preference = StartupPreference.Unconfigured;
    }

    public StartupPreference Preference { get; private set; }

    public bool IsEnabled
    {
        get { return Preference == StartupPreference.Enabled; }
    }

    public void ConfigureOnLaunch(bool background)
    {
        Preference = _persistence.ReadPreference();
        if (Preference == StartupPreference.Unconfigured)
        {
            if (!background)
                SetEnabled(true);
            return;
        }

        string currentCommand = _persistence.ReadRunCommand();
        if (Preference == StartupPreference.Enabled)
        {
            if (!String.Equals(currentCommand, _runCommand, StringComparison.Ordinal))
                _persistence.WriteRunCommand(_runCommand);
        }
        else if (currentCommand != null)
        {
            _persistence.DeleteRunCommand();
        }
    }

    public void SetEnabled(bool enabled)
    {
        StartupPreference originalPreference = _persistence.ReadPreference();
        string originalCommand = _persistence.ReadRunCommand();
        StartupPreference requestedPreference = enabled
            ? StartupPreference.Enabled
            : StartupPreference.Disabled;
        try
        {
            if (enabled)
                _persistence.WriteRunCommand(_runCommand);
            else
                _persistence.DeleteRunCommand();
            _persistence.WritePreference(requestedPreference);
            Preference = requestedPreference;
        }
        catch (Exception updateException)
        {
            try
            {
                if (originalCommand == null)
                    _persistence.DeleteRunCommand();
                else
                    _persistence.WriteRunCommand(originalCommand);
                _persistence.WritePreference(originalPreference);
                Preference = originalPreference;
            }
            catch (Exception rollbackException)
            {
                throw new InvalidOperationException(
                    "Could not update the Windows login startup setting, and restoring its previous state also failed.",
                    new AggregateException(updateException, rollbackException));
            }

            throw new InvalidOperationException(
                "Could not update the Windows login startup setting: " + updateException.Message,
                updateException);
        }
    }
}

internal sealed class RegistryStartupPersistence : IStartupPersistence
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string SettingsKeyPath = @"Software\QuickResume";
    private const string RunValueName = "QuickResume";
    private const string PreferenceValueName = "StartupPreference";

    public StartupPreference ReadPreference()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, false))
        {
            if (key == null)
                return StartupPreference.Unconfigured;
            object value = key.GetValue(PreferenceValueName, null);
            if (value == null)
                return StartupPreference.Unconfigured;
            if (!(value is int))
                throw new InvalidDataException("The Quick Resume startup preference has an invalid registry type.");

            int rawValue = (int)value;
            if (rawValue == (int)StartupPreference.Enabled)
                return StartupPreference.Enabled;
            if (rawValue == (int)StartupPreference.Disabled)
                return StartupPreference.Disabled;
            throw new InvalidDataException("The Quick Resume startup preference has an unknown value.");
        }
    }

    public string ReadRunCommand()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
        {
            if (key == null)
                return null;
            object value = key.GetValue(RunValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value == null)
                return null;
            string command = value as string;
            if (command == null)
                throw new InvalidDataException("The Quick Resume Run entry is not a string value.");
            return command;
        }
    }

    public void WriteRunCommand(string command)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
        {
            if (key == null)
                throw new InvalidOperationException("Windows could not create the current-user Run registry key.");
            key.SetValue(RunValueName, command, RegistryValueKind.String);
        }
    }

    public void DeleteRunCommand()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
        {
            if (key != null)
                key.DeleteValue(RunValueName, false);
        }
    }

    public void WritePreference(StartupPreference preference)
    {
        if (preference == StartupPreference.Unconfigured)
        {
            using (RegistryKey existing = Registry.CurrentUser.OpenSubKey(SettingsKeyPath, true))
            {
                if (existing != null)
                    existing.DeleteValue(PreferenceValueName, false);
            }
            return;
        }

        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath))
        {
            if (key == null)
                throw new InvalidOperationException("Windows could not create the Quick Resume settings key.");
            key.SetValue(PreferenceValueName, (int)preference, RegistryValueKind.DWord);
        }
    }
}

internal sealed class GameProcess
{
    public int Id;
    public string Name;
    public string WindowTitle;
    public long CreationTime;
    public IntPtr WindowHandle;

    public string DisplayName
    {
        get { return WindowTitle + " (" + Name + ", PID " + Id + ")"; }
    }
}

internal sealed class WindowSnapshot
{
    public IntPtr Handle;
    public WindowPlacement Placement;
    public bool WasVisible;
    public bool HiddenByApp;
}

internal sealed class SuspendedGame
{
    public GameProcess Process;
    public IntPtr ProcessHandle;
    public WindowSnapshot Window;
    public bool ProcessSuspended;
}

internal enum WindowRestoreResult
{
    NotNeeded,
    Restored,
    WindowClosed
}

[StructLayout(LayoutKind.Sequential)]
internal struct WindowPlacement
{
    public int Length;
    public int Flags;
    public int ShowCommand;
    public NativePoint MinPosition;
    public NativePoint MaxPosition;
    public NativeRect NormalPosition;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePoint
{
    public int X;
    public int Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

internal static class DpiControl
{
    private const int PerMonitorAwareness = 2;
    private const int SystemAwareness = 1;
    private static readonly IntPtr PerMonitorV2Context = new IntPtr(-4);

    [DllImport("shcore.dll", EntryPoint = "GetProcessDpiAwareness")]
    private static extern int GetProcessDpiAwarenessNative(IntPtr processHandle, out int awareness);

    [DllImport("user32.dll", EntryPoint = "SetProcessDpiAwarenessContext", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContextNative(IntPtr dpiContext);

    [DllImport("shcore.dll", EntryPoint = "SetProcessDpiAwareness")]
    private static extern int SetProcessDpiAwarenessNative(int awareness);

    [DllImport("user32.dll", EntryPoint = "SetProcessDPIAware", SetLastError = true)]
    private static extern bool SetProcessDpiAwareNative();

    public static void InitializeProcessAwareness()
    {
        try
        {
            if (SetProcessDpiAwarenessContextNative(PerMonitorV2Context))
                return;
        }
        catch (EntryPointNotFoundException)
        {
        }

        int awareness = GetProcessAwareness();
        if (awareness == PerMonitorAwareness)
            return;

        try
        {
            int result = SetProcessDpiAwarenessNative(PerMonitorAwareness);
            if (result == 0)
                return;
        }
        catch (EntryPointNotFoundException)
        {
        }

        awareness = GetProcessAwareness();
        if (awareness == PerMonitorAwareness || awareness == SystemAwareness)
            return;

        if (SetProcessDpiAwareNative() || GetProcessAwareness() == SystemAwareness)
            return;

        throw new Win32Exception(Marshal.GetLastWin32Error(),
            "Windows could not enable Per-Monitor DPI awareness for Quick Resume.");
    }

    public static int GetProcessAwareness()
    {
        int awareness;
        int result = GetProcessDpiAwarenessNative(IntPtr.Zero, out awareness);
        if (result != 0)
            throw new Win32Exception(result, "Could not read the process DPI awareness.");
        return awareness;
    }
}

internal static class WindowControl
{
    private const int ShowHide = 0;
    private const int ShowNormal = 1;
    private const int ShowMinimized = 2;
    private const int ShowMaximized = 3;
    private const uint WaitObject0 = 0;

    [DllImport("user32.dll", EntryPoint = "IsWindow", SetLastError = true)]
    private static extern bool IsWindowNative(IntPtr windowHandle);

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible", SetLastError = true)]
    private static extern bool IsWindowVisibleNative(IntPtr windowHandle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowPlacement(IntPtr windowHandle, ref WindowPlacement placement);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPlacement(IntPtr windowHandle, ref WindowPlacement placement);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(IntPtr windowHandle, int command);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out int processId);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLength", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLengthNative(IntPtr windowHandle);

    [DllImport("user32.dll", EntryPoint = "GetWindowText", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextNative(IntPtr windowHandle, StringBuilder text, int maximumCount);

    [DllImport("user32.dll", EntryPoint = "GetDpiForWindow", SetLastError = true)]
    private static extern uint GetDpiForWindowNative(IntPtr windowHandle);

    public static bool IsWindow(IntPtr windowHandle)
    {
        return windowHandle != IntPtr.Zero && IsWindowNative(windowHandle);
    }

    public static bool IsWindowVisible(IntPtr windowHandle)
    {
        return windowHandle != IntPtr.Zero && IsWindow(windowHandle) && IsWindowVisibleNative(windowHandle);
    }

    public static string GetWindowTitle(IntPtr windowHandle)
    {
        if (!IsWindow(windowHandle))
            return String.Empty;
        int length = GetWindowTextLengthNative(windowHandle);
        if (length <= 0)
            return String.Empty;
        StringBuilder text = new StringBuilder(length + 1);
        GetWindowTextNative(windowHandle, text, text.Capacity);
        return text.ToString();
    }

    public static int GetDpiForWindow(IntPtr windowHandle)
    {
        uint dpi = GetDpiForWindowNative(windowHandle);
        if (dpi == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the window DPI.");
        return (int)dpi;
    }

    public static bool IsMinimized(int showCommand)
    {
        return showCommand == 2 || showCommand == 7 || showCommand == 9 || showCommand == 11;
    }

    public static bool IsMaximized(int showCommand)
    {
        return showCommand == 3;
    }

    public static WindowSnapshot Capture(IntPtr windowHandle, int expectedProcessId)
    {
        EnsureOwnedWindow(windowHandle, expectedProcessId);
        WindowPlacement placement = new WindowPlacement();
        placement.Length = Marshal.SizeOf(typeof(WindowPlacement));
        if (!GetWindowPlacement(windowHandle, ref placement))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the game's original window placement.");

        WindowSnapshot snapshot = new WindowSnapshot();
        snapshot.Handle = windowHandle;
        snapshot.Placement = placement;
        snapshot.WasVisible = IsWindowVisibleNative(windowHandle);
        return snapshot;
    }

    public static void Hide(WindowSnapshot snapshot, int expectedProcessId)
    {
        if (snapshot == null || !snapshot.WasVisible)
            return;

        EnsureOwnedWindow(snapshot.Handle, expectedProcessId);
        if (!IsWindowVisibleNative(snapshot.Handle))
        {
            snapshot.WasVisible = false;
            return;
        }

        ShowWindow(snapshot.Handle, ShowHide);
        if (!IsWindow(snapshot.Handle))
        {
            snapshot.HiddenByApp = false;
            return;
        }
        if (IsWindowVisibleNative(snapshot.Handle))
            throw new InvalidOperationException("Windows did not hide the selected game window.");

        snapshot.HiddenByApp = true;
    }

    public static WindowRestoreResult Restore(WindowSnapshot snapshot, int expectedProcessId)
    {
        if (snapshot == null || !snapshot.HiddenByApp || !snapshot.WasVisible)
            return WindowRestoreResult.NotNeeded;
        if (!IsWindow(snapshot.Handle))
            return WindowRestoreResult.WindowClosed;

        int actualProcessId;
        if (GetWindowThreadProcessId(snapshot.Handle, out actualProcessId) == 0 ||
            actualProcessId != expectedProcessId)
            return WindowRestoreResult.WindowClosed;
        WindowPlacement placement = snapshot.Placement;
        placement.Length = Marshal.SizeOf(typeof(WindowPlacement));
        if (!SetWindowPlacement(snapshot.Handle, ref placement))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not restore the game's original window placement.");

        int showCommand = GetRestoreShowCommand(placement.ShowCommand);
        ShowWindow(snapshot.Handle, showCommand);
        if (!IsWindow(snapshot.Handle))
            return WindowRestoreResult.WindowClosed;
        if (!IsWindowVisibleNative(snapshot.Handle))
            throw new InvalidOperationException("The original game window is still hidden. Retry restoring it from Quick Resume.");

        snapshot.HiddenByApp = false;
        return WindowRestoreResult.Restored;
    }

    private static int GetRestoreShowCommand(int showCommand)
    {
        if (showCommand == ShowMinimized || showCommand == ShowMaximized || showCommand == ShowNormal)
            return showCommand;
        if ((showCommand >= 7 && showCommand <= 9) || showCommand == 11)
            return showCommand;
        return ShowNormal;
    }

    private static void EnsureOwnedWindow(IntPtr windowHandle, int expectedProcessId)
    {
        if (windowHandle == IntPtr.Zero || !IsWindow(windowHandle))
            throw new InvalidOperationException("The selected game window has closed. Refresh the list and try again.");

        int actualProcessId;
        if (GetWindowThreadProcessId(windowHandle, out actualProcessId) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not verify the selected game window.");
        if (actualProcessId != expectedProcessId)
            throw new InvalidOperationException("The selected window handle is no longer owned by the selected process. Refresh the list and try again.");
    }
}

internal static class ProcessControl
{
    private const uint ProcessSuspendResume = 0x0800;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint WaitObject0 = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr processHandle,
        out NativeFileTime creationTime,
        out NativeFileTime exitTime,
        out NativeFileTime kernelTime,
        out NativeFileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);

    public static IntPtr OpenForSuspension(int processId)
    {
        IntPtr handle = OpenProcess(
            ProcessSuspendResume | ProcessQueryLimitedInformation | Synchronize,
            false,
            processId);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "Windows could not open this process. It may have exited or require different permissions.");
        return handle;
    }

    public static long GetCreationTime(IntPtr handle)
    {
        NativeFileTime creation;
        NativeFileTime exit;
        NativeFileTime kernel;
        NativeFileTime user;
        if (!GetProcessTimes(handle, out creation, out exit, out kernel, out user))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not verify the selected process.");
        return ((long)creation.High << 32) | creation.Low;
    }

    public static int Suspend(IntPtr handle)
    {
        return NtSuspendProcess(handle);
    }

    public static int Resume(IntPtr handle)
    {
        return NtResumeProcess(handle);
    }

    public static bool HasExited(IntPtr handle)
    {
        uint result = WaitForSingleObject(handle, 0);
        if (result == WaitObject0)
            return true;
        if (result == 0x00000102)
            return false;
        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not check whether the game is still running.");
    }

    public static void Close(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
            CloseHandle(handle);
    }

    public static string DescribeNtStatus(string operation, int status)
    {
        uint errorCode = RtlNtStatusToDosError(status);
        string explanation = errorCode == 0xFFFFFFFF
            ? "Windows returned an unrecognized status."
            : new Win32Exception((int)errorCode).Message;
        return operation + " failed (NTSTATUS 0x" + status.ToString("X8") + "): " + explanation;
    }
}

internal static class QuickResumePalette
{
    public static readonly Color Canvas = Color.FromArgb(15, 18, 24);
    public static readonly Color Surface = Color.FromArgb(25, 30, 39);
    public static readonly Color SurfaceRaised = Color.FromArgb(31, 37, 48);
    public static readonly Color Selected = Color.FromArgb(38, 55, 53);
    public static readonly Color Border = Color.FromArgb(58, 68, 82);
    public static readonly Color Text = Color.FromArgb(239, 243, 248);
    public static readonly Color Muted = Color.FromArgb(182, 192, 205);
    public static readonly Color Accent = Color.FromArgb(145, 224, 181);
    public static readonly Color AccentText = Color.FromArgb(17, 29, 25);
    public static readonly Color Error = Color.FromArgb(255, 151, 143);
}

internal sealed class QuickResumeForm : Form
{
    internal const float DesignDpi = 96F;
    private const int ListViewGetHeaderMessage = 0x101F;
    private readonly ListView _processList;
    private readonly Button _actionButton;
    private readonly Button _refreshButton;
    private readonly Label _titleLabel;
    private readonly Label _statusLabel;
    private readonly Label _noticeLabel;
    private readonly TableLayoutPanel _layoutPanel;
    private readonly ContextMenuStrip _trayMenu;
    private readonly NotifyIcon _trayIcon;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly ImageList _rowImages;
    private readonly Icon _appIcon;
    private readonly bool _startInBackground;
    private readonly StartupManager _startupManager;
    private string _startupError;
    private SuspendedGame _activeGame;
    private bool _exitRequested;
    private bool _initialShowSuppressed;

    public QuickResumeForm()
        : this(false, null, null)
    {
    }

    public QuickResumeForm(bool startInBackground, StartupManager startupManager, string startupError)
    {
        _startInBackground = startInBackground;
        _startupManager = startupManager;
        _startupError = startupError;
        Text = "Quick Resume";
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 10F, FontStyle.Regular, GraphicsUnit.Point);
        BackColor = QuickResumePalette.Canvas;
        ForeColor = QuickResumePalette.Text;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(780, 560);
        MinimumSize = new Size(640, 460);
        KeyPreview = true;
        ShowInTaskbar = !startInBackground;

        _layoutPanel = new TableLayoutPanel();
        _layoutPanel.Dock = DockStyle.Fill;
        _layoutPanel.Padding = new Padding(24);
        _layoutPanel.BackColor = QuickResumePalette.Canvas;
        _layoutPanel.ColumnCount = 1;
        _layoutPanel.RowCount = 5;
        _layoutPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _layoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));
        _layoutPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        _layoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 54F));
        _layoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
        _layoutPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));
        Controls.Add(_layoutPanel);

        TableLayoutPanel header = new TableLayoutPanel();
        header.Dock = DockStyle.Fill;
        header.ColumnCount = 2;
        header.RowCount = 1;
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _titleLabel = new Label();
        _titleLabel.Text = "遊戲 / 可見程序";
        _titleLabel.Font = new Font(Font.FontFamily, 17F, FontStyle.Bold);
        _titleLabel.ForeColor = QuickResumePalette.Text;
        _titleLabel.TextAlign = ContentAlignment.MiddleLeft;
        _titleLabel.Dock = DockStyle.Fill;
        header.Controls.Add(_titleLabel, 0, 0);

        _refreshButton = new Button();
        _refreshButton.Text = "重新整理";
        _refreshButton.AutoSize = true;
        _refreshButton.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _refreshButton.MinimumSize = new Size(116, 34);
        _refreshButton.Font = new Font(Font.FontFamily, 9.5F, FontStyle.Regular);
        _refreshButton.BackColor = QuickResumePalette.SurfaceRaised;
        _refreshButton.ForeColor = QuickResumePalette.Text;
        _refreshButton.FlatStyle = FlatStyle.Flat;
        _refreshButton.FlatAppearance.BorderColor = QuickResumePalette.Border;
        _refreshButton.FlatAppearance.BorderSize = 1;
        _refreshButton.Dock = DockStyle.Fill;
        _refreshButton.Margin = new Padding(8, 4, 0, 4);
        _refreshButton.Click += RefreshProcessList;
        header.Controls.Add(_refreshButton, 1, 0);
        _layoutPanel.Controls.Add(header, 0, 0);

        _rowImages = new ImageList();
        _rowImages.ColorDepth = ColorDepth.Depth32Bit;
        _rowImages.ImageSize = new Size(1, 38);
        _processList = new ListView();
        _processList.Dock = DockStyle.Fill;
        _processList.View = View.Details;
        _processList.FullRowSelect = true;
        _processList.MultiSelect = false;
        _processList.HideSelection = false;
        _processList.OwnerDraw = true;
        _processList.BorderStyle = BorderStyle.FixedSingle;
        _processList.GridLines = false;
        _processList.BackColor = QuickResumePalette.Surface;
        _processList.ForeColor = QuickResumePalette.Text;
        _processList.Font = new Font(Font.FontFamily, 10F, FontStyle.Regular);
        _processList.SmallImageList = _rowImages;
        _processList.Columns.Add("視窗", 420);
        _processList.Columns.Add("程序", 250);
        _processList.SelectedIndexChanged += OnSelectionChanged;
        _processList.DoubleClick += OnActionButtonClick;
        _processList.DrawColumnHeader += DrawColumnHeader;
        _processList.DrawItem += DrawItem;
        _processList.DrawSubItem += DrawSubItem;
        _processList.Resize += ResizeColumns;
        _layoutPanel.Controls.Add(_processList, 0, 1);

        _actionButton = new Button();
        _actionButton.Text = "選取要暫停的遊戲";
        _actionButton.Font = new Font(Font.FontFamily, 11F, FontStyle.Bold);
        _actionButton.BackColor = QuickResumePalette.Accent;
        _actionButton.ForeColor = QuickResumePalette.AccentText;
        _actionButton.FlatStyle = FlatStyle.Flat;
        _actionButton.FlatAppearance.BorderSize = 0;
        _actionButton.Dock = DockStyle.Fill;
        _actionButton.Margin = new Padding(0, 8, 0, 8);
        _actionButton.Click += OnActionButtonClick;
        _layoutPanel.Controls.Add(_actionButton, 0, 2);

        _statusLabel = new Label();
        _statusLabel.Text = "準備就緒";
        _statusLabel.ForeColor = QuickResumePalette.Muted;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.AutoEllipsis = true;
        _layoutPanel.Controls.Add(_statusLabel, 0, 3);

        _noticeLabel = new Label();
        _noticeLabel.Text = "RAM 暫停非存檔；多人／反作弊不保證";
        _noticeLabel.Font = new Font(Font.FontFamily, 9F, FontStyle.Regular);
        _noticeLabel.ForeColor = QuickResumePalette.Muted;
        _noticeLabel.Dock = DockStyle.Fill;
        _noticeLabel.TextAlign = ContentAlignment.MiddleLeft;
        _layoutPanel.Controls.Add(_noticeLabel, 0, 4);

        _trayMenu = new ContextMenuStrip();
        _trayMenu.BackColor = QuickResumePalette.SurfaceRaised;
        _trayMenu.ForeColor = QuickResumePalette.Text;
        _trayMenu.Font = new Font(Font.FontFamily, 10F, FontStyle.Regular);
        _trayMenu.ShowImageMargin = false;
        _trayMenu.Opening += BuildTrayMenu;

        _appIcon = LoadEmbeddedApplicationIcon();
        Icon = _appIcon;
        _trayIcon = new NotifyIcon();
        _trayIcon.Icon = _appIcon;
        _trayIcon.Text = "Quick Resume";
        _trayIcon.ContextMenuStrip = _trayMenu;
        _trayIcon.Visible = true;
        _trayIcon.MouseClick += OnTrayIconClick;
        if (!String.IsNullOrEmpty(startupError))
            _trayIcon.ShowBalloonTip(5000, "Quick Resume", startupError, ToolTipIcon.Error);

        _timer = new System.Windows.Forms.Timer();
        _timer.Interval = 1000;
        _timer.Tick += OnTimerTick;
        _timer.Start();

        FormClosing += OnFormClosing;
        FormClosed += OnFormClosed;
        DpiChanged += OnDpiChanged;
        Load += delegate
        {
            ApplyDpiLayout(WindowControl.GetDpiForWindow(Handle), true);
            RefreshProcessList(null, EventArgs.Empty);
            if (!String.IsNullOrEmpty(_startupError))
                SetStatus("登入啟動設定失敗 · " + _startupError, true);
        };
        Shown += delegate { SetRowHeight(); ResizeColumns(null, EventArgs.Empty); };
        RefreshProcessList(null, EventArgs.Empty);
        UpdateActionButton();
        if (!String.IsNullOrEmpty(startupError))
            SetStatus("登入啟動設定失敗 · " + startupError, true);
    }

    private void OnDpiChanged(object sender, DpiChangedEventArgs eventArgs)
    {
        ApplyDpiLayout(eventArgs.DeviceDpiNew, false);
    }

    internal static Size ScaleLogicalSize(Size logicalSize, int dpi)
    {
        float factor = dpi / DesignDpi;
        return new Size((int)Math.Round(logicalSize.Width * factor),
            (int)Math.Round(logicalSize.Height * factor));
    }

    internal static int ScaleLogical(int logicalValue, int dpi)
    {
        return (int)Math.Round(logicalValue * dpi / DesignDpi);
    }

    private void ApplyDpiLayout(int dpi, bool resizeWindow)
    {
        if (dpi <= 0)
            throw new InvalidOperationException("Windows reported an invalid DPI for the Quick Resume window.");

        _layoutPanel.Padding = new Padding(ScaleLogical(24, dpi));
        _layoutPanel.RowStyles[0].Height = ScaleLogical(48, dpi);
        _layoutPanel.RowStyles[2].Height = ScaleLogical(54, dpi);
        _layoutPanel.RowStyles[3].Height = ScaleLogical(34, dpi);
        _layoutPanel.RowStyles[4].Height = ScaleLogical(28, dpi);
        _refreshButton.MinimumSize = ScaleLogicalSize(new Size(116, 34), dpi);
        _refreshButton.Padding = new Padding(ScaleLogical(8, dpi), ScaleLogical(3, dpi),
            ScaleLogical(8, dpi), ScaleLogical(3, dpi));
        _refreshButton.Margin = new Padding(ScaleLogical(8, dpi), ScaleLogical(4, dpi), 0, ScaleLogical(4, dpi));
        _actionButton.Margin = new Padding(0, ScaleLogical(8, dpi), 0, ScaleLogical(8, dpi));
        MinimumSize = ScaleLogicalSize(new Size(640, 460), dpi);

        if (resizeWindow)
        {
            ClientSize = ScaleLogicalSize(new Size(780, 560), dpi);
            Rectangle workArea = Screen.FromHandle(Handle).WorkingArea;
            Location = new Point(workArea.Left + (workArea.Width - Width) / 2,
                workArea.Top + (workArea.Height - Height) / 2);
        }

        SetRowHeight();
        ResizeColumns(null, EventArgs.Empty);
    }

    private static Icon LoadEmbeddedApplicationIcon()
    {
        string executablePath = Application.ExecutablePath;
        if (String.IsNullOrEmpty(executablePath) || !File.Exists(executablePath))
            throw new InvalidOperationException("Quick Resume could not locate its executable to load the embedded icon.");

        try
        {
            Icon extracted = Icon.ExtractAssociatedIcon(executablePath);
            if (extracted == null)
                throw new InvalidOperationException("Windows returned no icon resource.");
            try
            {
                return (Icon)extracted.Clone();
            }
            finally
            {
                extracted.Dispose();
            }
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "Could not load the embedded Quick Resume icon from " + executablePath + ".", exception);
        }
    }

    private void SetRowHeight()
    {
        int dpi = WindowControl.GetDpiForWindow(Handle);
        int rowHeight = Math.Max(32, (int)Math.Round(38F * dpi / DesignDpi));
        _rowImages.Images.Clear();
        _rowImages.ImageSize = new Size(1, rowHeight);
        using (Bitmap spacer = new Bitmap(1, rowHeight))
            _rowImages.Images.Add(spacer);
    }

    private void ResizeColumns(object sender, EventArgs eventArgs)
    {
        if (_processList.Columns.Count < 2)
            return;
        int availableWidth = GetProcessHeaderWidth();
        int windowColumnWidth = (int)(availableWidth * 0.62);
        _processList.Columns[0].Width = windowColumnWidth;
        _processList.Columns[1].Width = Math.Max(100, availableWidth - windowColumnWidth);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessage", SetLastError = false)]
    private static extern IntPtr SendMessage(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetClientRect", SetLastError = true)]
    private static extern bool GetClientRect(IntPtr windowHandle, out NativeRect rectangle);

    internal int GetProcessHeaderWidth()
    {
        if (!_processList.IsHandleCreated)
            return Math.Max(120, _processList.ClientSize.Width - 2);

        IntPtr headerHandle = SendMessage(_processList.Handle, ListViewGetHeaderMessage, IntPtr.Zero, IntPtr.Zero);
        NativeRect bounds;
        if (headerHandle != IntPtr.Zero && GetClientRect(headerHandle, out bounds))
            return Math.Max(120, bounds.Right - bounds.Left);
        return Math.Max(120, _processList.ClientSize.Width - 2);
    }

    private static string GetWindowsDirectoryPrefix()
    {
        string directory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (String.IsNullOrEmpty(directory))
            return String.Empty;
        return Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private List<GameProcess> EnumerateVisibleProcesses()
    {
        List<GameProcess> result = new List<GameProcess>();
        int currentProcessId;
        int currentSessionId;
        using (Process current = Process.GetCurrentProcess())
        {
            currentProcessId = current.Id;
            currentSessionId = current.SessionId;
        }
        string windowsPrefix = GetWindowsDirectoryPrefix();
        Process[] processes = Process.GetProcesses();
        try
        {
            foreach (Process process in processes)
            {
                try
                {
                    if (process.Id <= 4 || process.Id == currentProcessId || process.SessionId != currentSessionId)
                        continue;

                    string processName = process.ProcessName;
                    if (IsNvidiaOverlay(processName, null))
                        continue;

                    IntPtr windowHandle = process.MainWindowHandle;
                    string windowTitle = process.MainWindowTitle;
                    if (IsNvidiaOverlay(processName, windowTitle))
                        continue;
                    if (windowHandle == IntPtr.Zero || String.IsNullOrWhiteSpace(windowTitle) ||
                        !WindowControl.IsWindowVisible(windowHandle))
                        continue;

                    string executablePath = process.MainModule.FileName;
                    if (String.IsNullOrWhiteSpace(executablePath))
                        continue;
                    executablePath = Path.GetFullPath(executablePath);
                    if (windowsPrefix.Length > 0 &&
                        executablePath.StartsWith(windowsPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    GameProcess entry = new GameProcess();
                    entry.Id = process.Id;
                    entry.Name = processName;
                    entry.WindowTitle = windowTitle;
                    entry.WindowHandle = windowHandle;
                    entry.CreationTime = process.StartTime.ToUniversalTime().ToFileTimeUtc();
                    result.Add(entry);
                }
                catch (InvalidOperationException)
                {
                }
                catch (Win32Exception)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
                catch (NotSupportedException)
                {
                }
                catch (SecurityException)
                {
                }
                catch (ArgumentException)
                {
                }
            }
        }
        finally
        {
            foreach (Process process in processes)
                process.Dispose();
        }

        result.Sort(delegate(GameProcess left, GameProcess right)
        {
            return String.Compare(left.WindowTitle, right.WindowTitle, StringComparison.CurrentCultureIgnoreCase);
        });
        return result;
    }

    internal static bool IsNvidiaOverlay(string processName, string windowTitle)
    {
        return String.Equals(processName, "NVIDIA Overlay", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(windowTitle, "NVIDIA GeForce Overlay", StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshProcessList(object sender, EventArgs eventArgs)
    {
        int selectedProcessId = SelectedProcess == null ? -1 : SelectedProcess.Id;
        List<GameProcess> processes;
        try
        {
            processes = EnumerateVisibleProcesses();
        }
        catch (Exception exception)
        {
            SetStatus("無法讀取程序清單 · " + exception.Message, true);
            return;
        }

        _processList.BeginUpdate();
        try
        {
            _processList.Items.Clear();
            foreach (GameProcess process in processes)
            {
                ListViewItem item = new ListViewItem(process.WindowTitle, 0);
                item.SubItems.Add(process.Name);
                item.Tag = process;
                _processList.Items.Add(item);
                if (process.Id == selectedProcessId)
                    item.Selected = true;
            }
        }
        finally
        {
            _processList.EndUpdate();
        }

        if (processes.Count == 0)
            SetStatus("沒有可用的可見遊戲視窗。");
        else
            SetStatus("找到 " + processes.Count + " 個可見程序。");
        UpdateActionButton();
    }

    private GameProcess SelectedProcess
    {
        get
        {
            if (_processList.SelectedItems.Count == 0)
                return null;
            return _processList.SelectedItems[0].Tag as GameProcess;
        }
    }

    private void DrawColumnHeader(object sender, DrawListViewColumnHeaderEventArgs eventArgs)
    {
        using (SolidBrush background = new SolidBrush(QuickResumePalette.SurfaceRaised))
            eventArgs.Graphics.FillRectangle(background, eventArgs.Bounds);
        Rectangle bounds = eventArgs.Bounds;
        bounds.X += 12;
        TextRenderer.DrawText(eventArgs.Graphics, eventArgs.Header.Text, _processList.Font, bounds,
            QuickResumePalette.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }

    private void DrawItem(object sender, DrawListViewItemEventArgs eventArgs)
    {
        Color rowColor = eventArgs.Item.Selected
            ? QuickResumePalette.Selected
            : (eventArgs.ItemIndex % 2 == 0 ? QuickResumePalette.Surface : QuickResumePalette.SurfaceRaised);
        Rectangle rowBounds = new Rectangle(0, eventArgs.Bounds.Top,
            _processList.ClientSize.Width, eventArgs.Bounds.Height);
        using (SolidBrush background = new SolidBrush(rowColor))
            eventArgs.Graphics.FillRectangle(background, rowBounds);

    }

    private void DrawSubItem(object sender, DrawListViewSubItemEventArgs eventArgs)
    {
        Color rowColor = eventArgs.Item.Selected
            ? QuickResumePalette.Selected
            : (eventArgs.ItemIndex % 2 == 0 ? QuickResumePalette.Surface : QuickResumePalette.SurfaceRaised);
        using (SolidBrush background = new SolidBrush(rowColor))
            eventArgs.Graphics.FillRectangle(background, eventArgs.Bounds);

        if (eventArgs.Item.Selected && eventArgs.ColumnIndex == 0)
        {
            using (SolidBrush marker = new SolidBrush(QuickResumePalette.Accent))
                eventArgs.Graphics.FillRectangle(marker, eventArgs.Bounds.Left, eventArgs.Bounds.Top + 4,
                    3, Math.Max(4, eventArgs.Bounds.Height - 8));
        }

        Rectangle textBounds = eventArgs.Bounds;
        textBounds.X += eventArgs.ColumnIndex == 0 ? 14 : 10;
        textBounds.Width -= eventArgs.ColumnIndex == 0 ? 18 : 14;
        Color textColor = eventArgs.ColumnIndex == 0 ? QuickResumePalette.Text : QuickResumePalette.Muted;
        TextRenderer.DrawText(eventArgs.Graphics, eventArgs.SubItem.Text, _processList.Font, textBounds,
            textColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }

    private void OnSelectionChanged(object sender, EventArgs eventArgs)
    {
        UpdateActionButton();
    }

    private void UpdateActionButton()
    {
        if (_activeGame == null)
        {
            _actionButton.Text = "暫停所選遊戲";
            _actionButton.Enabled = SelectedProcess != null;
            return;
        }

        _actionButton.Text = _activeGame.ProcessSuspended
            ? "繼續 " + _activeGame.Process.WindowTitle
            : "重試還原遊戲視窗";
        _actionButton.Enabled = true;
    }

    private void OnActionButtonClick(object sender, EventArgs eventArgs)
    {
        if (_activeGame != null)
            ResumeActiveGame();
        else
            SuspendSelectedGame(SelectedProcess, false);
    }

    private void SuspendSelectedGame(GameProcess game, bool fromTray)
    {
        if (game == null)
        {
            SetStatus("請先選取一個可見遊戲視窗。", true);
            return;
        }
        if (_activeGame != null)
        {
            SetStatus("已有暫停中的遊戲，請先繼續它。", true);
            return;
        }

        IntPtr processHandle = IntPtr.Zero;
        WindowSnapshot window = null;
        try
        {
            SetStatus("正在暫停 " + game.WindowTitle + "…");
            processHandle = ProcessControl.OpenForSuspension(game.Id);
            if (ProcessControl.GetCreationTime(processHandle) != game.CreationTime)
                throw new InvalidOperationException("程序清單中的 PID 已被重用，請重新整理後再試。");

            window = WindowControl.Capture(game.WindowHandle, game.Id);
            WindowControl.Hide(window, game.Id);

            if (ProcessControl.HasExited(processHandle))
                throw new InvalidOperationException("遊戲已結束，無法暫停。");

            int status = ProcessControl.Suspend(processHandle);
            if (status != 0)
                throw new InvalidOperationException(ProcessControl.DescribeNtStatus("NtSuspendProcess", status));

            _activeGame = new SuspendedGame();
            _activeGame.Process = game;
            _activeGame.ProcessHandle = processHandle;
            _activeGame.Window = window;
            _activeGame.ProcessSuspended = true;
            processHandle = IntPtr.Zero;
            window = null;
            SetStatus("已暫停 " + game.WindowTitle + "；視窗已從工作列隱藏。");
        }
        catch (Exception exception)
        {
            string message = "暫停失敗 · " + exception.Message;
            if (window != null && window.HiddenByApp)
            {
                try
                {
                    WindowRestoreResult restore = WindowControl.Restore(window, game.Id);
                    if (restore == WindowRestoreResult.WindowClosed)
                    {
                        message += " 遊戲視窗已關閉或由其他程序取代。";
                    }
                }
                catch (Exception restoreException)
                {
                    _activeGame = new SuspendedGame();
                    _activeGame.Process = game;
                    _activeGame.Window = window;
                    _activeGame.ProcessSuspended = false;
                    message += " 原視窗也無法恢復，請從主畫面或系統匣重試：" + restoreException.Message;
                }
            }

            SetStatus(message, true);
            if (processHandle != IntPtr.Zero)
                ProcessControl.Close(processHandle);
            if (fromTray || !Visible)
                ShowMainWindow();
        }
        finally
        {
            UpdateActionButton();
            RebuildTrayMenu();
        }
    }

    private void ResumeActiveGame()
    {
        if (_activeGame == null)
            return;

        SuspendedGame game = _activeGame;
        try
        {
            if (game.ProcessSuspended)
            {
                if (game.ProcessHandle == IntPtr.Zero)
                    throw new InvalidOperationException("找不到遊戲程序控制代碼，無法確認已恢復。");

                if (ProcessControl.HasExited(game.ProcessHandle))
                {
                    game.ProcessSuspended = false;
                    ProcessControl.Close(game.ProcessHandle);
                    game.ProcessHandle = IntPtr.Zero;
                }
                else
                {
                    int status = ProcessControl.Resume(game.ProcessHandle);
                    if (status != 0)
                        throw new InvalidOperationException(ProcessControl.DescribeNtStatus("NtResumeProcess", status));

                    game.ProcessSuspended = false;
                    ProcessControl.Close(game.ProcessHandle);
                    game.ProcessHandle = IntPtr.Zero;
                }
            }

            WindowRestoreResult result = WindowControl.Restore(game.Window, game.Process.Id);
            _activeGame = null;
            SetStatus(result == WindowRestoreResult.WindowClosed
                ? "遊戲已繼續；原視窗已關閉或由其他程序取代，無需還原。"
                : "已繼續 " + game.Process.WindowTitle + "，並還原原視窗狀態。");
        }
        catch (Exception exception)
        {
            SetStatus((game.ProcessSuspended
                ? "繼續失敗 · 遊戲仍可能暫停，請保持 Quick Resume 執行並重試 · "
                : "遊戲已繼續，但原視窗尚未還原；可重試 · ") + exception.Message, true);
            if (!Visible)
                ShowMainWindow();
        }
        finally
        {
            UpdateActionButton();
            RebuildTrayMenu();
        }
    }

    private void MonitorActiveGame()
    {
        if (_activeGame == null || !_activeGame.ProcessSuspended || _activeGame.ProcessHandle == IntPtr.Zero)
            return;

        try
        {
            if (ProcessControl.HasExited(_activeGame.ProcessHandle))
            {
                SuspendedGame exited = _activeGame;
                ProcessControl.Close(exited.ProcessHandle);
                exited.ProcessHandle = IntPtr.Zero;
                exited.ProcessSuspended = false;
                WindowRestoreResult result = WindowControl.Restore(exited.Window, exited.Process.Id);
                _activeGame = null;
                SetStatus(result == WindowRestoreResult.WindowClosed
                    ? exited.Process.WindowTitle + " 已結束，且原視窗已關閉或由其他程序取代。"
                    : exited.Process.WindowTitle + " 已結束；已還原原視窗。");
                UpdateActionButton();
                RebuildTrayMenu();
            }
        }
        catch (Exception exception)
        {
            SetStatus("無法確認遊戲程序狀態 · " + exception.Message, true);
        }
    }

    private void OnTimerTick(object sender, EventArgs eventArgs)
    {
        MonitorActiveGame();
    }

    private void SetStatus(string text, bool isError = false)
    {
        _statusLabel.Text = text;
        _statusLabel.ForeColor = isError ? QuickResumePalette.Error : QuickResumePalette.Muted;
    }

    private void BuildTrayMenu(object sender, System.ComponentModel.CancelEventArgs eventArgs)
    {
        RebuildTrayMenu();
    }

    private void RebuildTrayMenu()
    {
        if (_trayMenu == null || _trayMenu.IsDisposed)
            return;

        _trayMenu.Items.Clear();
        if (_activeGame != null)
        {
            SuspendedGame active = _activeGame;
            string action = active.ProcessSuspended ? "繼續 " : "重試還原 ";
            ToolStripMenuItem resumeItem = new ToolStripMenuItem(action + active.Process.WindowTitle);
            resumeItem.Click += delegate { ResumeActiveGame(); };
            _trayMenu.Items.Add(resumeItem);
        }
        else
        {
            ToolStripMenuItem heading = new ToolStripMenuItem("選擇遊戲並暫停");
            heading.Enabled = false;
            _trayMenu.Items.Add(heading);

            List<GameProcess> games;
            try
            {
                games = EnumerateVisibleProcesses();
            }
            catch (Exception exception)
            {
                ToolStripMenuItem errorItem = new ToolStripMenuItem("無法讀取程序清單：" + exception.Message);
                errorItem.Enabled = false;
                errorItem.ToolTipText = exception.Message;
                _trayMenu.Items.Add(errorItem);
                games = new List<GameProcess>();
            }

            if (games.Count == 0)
            {
                ToolStripMenuItem emptyItem = new ToolStripMenuItem("沒有可用的可見遊戲視窗");
                emptyItem.Enabled = false;
                _trayMenu.Items.Add(emptyItem);
            }
            else
            {
                foreach (GameProcess game in games)
                {
                    GameProcess selected = game;
                    ToolStripMenuItem gameItem = new ToolStripMenuItem(game.WindowTitle + "  ·  " + game.Name);
                    gameItem.Click += delegate { SuspendSelectedGame(selected, true); };
                    _trayMenu.Items.Add(gameItem);
                }
            }
        }

        if (_startupManager != null)
        {
            ToolStripMenuItem startupItem = new ToolStripMenuItem("登入 Windows 後在背景啟動");
            startupItem.CheckOnClick = true;
            startupItem.Checked = _startupManager.IsEnabled;
            startupItem.Click += delegate
            {
                try
                {
                    _startupManager.SetEnabled(startupItem.Checked);
                    _startupError = null;
                    SetStatus(startupItem.Checked
                        ? "已啟用登入後背景啟動。"
                        : "已停用登入後背景啟動。");
                }
                catch (Exception exception)
                {
                    startupItem.Checked = _startupManager.IsEnabled;
                    _startupError = exception.Message;
                    SetStatus("無法更新登入後背景啟動設定 · " + exception.Message, true);
                    if (!Visible)
                        ShowMainWindow();
                }
            };
            _trayMenu.Items.Add(startupItem);

            if (!String.IsNullOrEmpty(_startupError))
            {
                ToolStripMenuItem startupErrorItem = new ToolStripMenuItem("自動啟動設定錯誤：" + _startupError);
                startupErrorItem.Enabled = false;
                startupErrorItem.ToolTipText = _startupError;
                _trayMenu.Items.Add(startupErrorItem);
            }
        }

        _trayMenu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem openItem = new ToolStripMenuItem("開啟 Quick Resume");
        openItem.Click += delegate { ShowMainWindow(); };
        _trayMenu.Items.Add(openItem);

        ToolStripMenuItem exitItem = new ToolStripMenuItem("安全結束");
        exitItem.Click += delegate { ExitSafely(); };
        _trayMenu.Items.Add(exitItem);
    }

    private void OnTrayIconClick(object sender, MouseEventArgs eventArgs)
    {
        if (eventArgs.Button == MouseButtons.Left)
        {
            if (_activeGame != null)
                ResumeActiveGame();
            else
                ShowMainWindow();
        }
    }

    private void ShowMainWindow()
    {
        _initialShowSuppressed = true;
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void SetVisibleCore(bool value)
    {
        if (_startInBackground && value && !_initialShowSuppressed)
        {
            _initialShowSuppressed = true;
            base.SetVisibleCore(false);
            return;
        }

        if (value)
            _initialShowSuppressed = true;
        base.SetVisibleCore(value);
    }

    private void ExitSafely()
    {
        if (_activeGame != null)
        {
            ResumeActiveGame();
            if (_activeGame != null)
                return;
        }

        _exitRequested = true;
        Close();
    }

    private void OnFormClosing(object sender, FormClosingEventArgs eventArgs)
    {
        if (!_exitRequested && eventArgs.CloseReason == CloseReason.UserClosing)
        {
            eventArgs.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            SetStatus("Quick Resume 已留在系統匣。");
            return;
        }

        if (_activeGame != null)
        {
            ResumeActiveGame();
            if (_activeGame != null &&
                eventArgs.CloseReason != CloseReason.WindowsShutDown &&
                eventArgs.CloseReason != CloseReason.TaskManagerClosing)
            {
                eventArgs.Cancel = true;
                _exitRequested = false;
            }
        }
    }

    private void OnFormClosed(object sender, FormClosedEventArgs eventArgs)
    {
        _timer.Stop();
        _timer.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _appIcon.Dispose();
        _trayMenu.Dispose();
        _rowImages.Dispose();
        if (_activeGame != null && _activeGame.ProcessHandle != IntPtr.Zero)
        {
            ProcessControl.Close(_activeGame.ProcessHandle);
            _activeGame.ProcessHandle = IntPtr.Zero;
        }
    }
}
