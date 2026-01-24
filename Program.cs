#nullable disable

using Microsoft.Toolkit.Uwp.Notifications;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ChrosTouchServer
{
    static class Program
    {
        private const string APP_ID = "Chros.TouchServer.App.v1";
        private const string TASK_NAME = "ChrosTouchServerAutoStart"; 

        static NotifyIcon trayIcon;
        static bool isConnected = false;
        static bool isUsbError = false;

        static DateTime lastPacketTime = DateTime.MinValue;
        static DateTime lastErrorTime = DateTime.MinValue;
        static UdpClient udpServer;
        static CancellationTokenSource cts;

        static Rectangle targetScreenBounds;
        static string targetDeviceName = "";
        
        static string notificationPngPath;
        static Icon currentIconHandle;

        [STAThread]
        static void Main()
        {
            // ★修正1: 起動直後に3秒待機する
            // Windowsのタスクバーや入力システムが完全に立ち上がるのを待つため
            Thread.Sleep(3000);

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            SetProcessAumid();
            
            // ★修正2: 待機後にタッチ注入を初期化 (失敗時はログなどを出すのが理想だが今回は続行)
            NativeMethods.InitializeTouchInjection(10, 1);
            
            PrepareNotificationImage();

            var screen = Screen.AllScreens.FirstOrDefault(s => !s.Primary) ?? Screen.PrimaryScreen;
            targetScreenBounds = screen.Bounds;
            targetDeviceName = screen.DeviceName;

            trayIcon = new NotifyIcon();
            PrepareBaseIcon(); 
            trayIcon.Visible = true;
            
            ContextMenuStrip contextMenu = new ContextMenuStrip();
            ToolStripMenuItem displayMenu = new ToolStripMenuItem("Select Target Display");
            contextMenu.Items.Add(displayMenu);
            displayMenu.DropDownOpening += (s, e) => RefreshDisplayMenu(displayMenu);

            contextMenu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem autoStartItem = new ToolStripMenuItem("Run at Startup");
            autoStartItem.Click += (s, e) => ToggleAutoStart(autoStartItem);
            autoStartItem.Checked = IsTaskRegistered(); 
            contextMenu.Items.Add(autoStartItem);

            contextMenu.Items.Add(new ToolStripSeparator());
            contextMenu.Items.Add("Exit", null, (s, e) => ExitApp());
            trayIcon.ContextMenuStrip = contextMenu;

            UpdateTrayIcon();

            cts = new CancellationTokenSource();
            Thread serverThread = new Thread(() => ReceiveLoop(cts.Token));
            serverThread.IsBackground = true;
            serverThread.Start();

            Thread monitorThread = new Thread(() => MonitorConnection(cts.Token));
            monitorThread.IsBackground = true;
            monitorThread.Start();

            // 起動通知
            ShowToast("Chros Touch Server Started", $"Target: {GetFriendlyName(targetDeviceName)}");

            Application.Run();
        }

        // --- タスクスケジューラ操作ロジック ---
        static bool IsTaskRegistered()
        {
            try
            {
                Process p = new Process();
                p.StartInfo.FileName = "schtasks";
                p.StartInfo.Arguments = $"/query /tn \"{TASK_NAME}\"";
                p.StartInfo.CreateNoWindow = true;
                p.StartInfo.UseShellExecute = false;
                p.Start();
                p.WaitForExit();
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        static void ToggleAutoStart(ToolStripMenuItem item)
        {
            string exePath = Application.ExecutablePath;
            bool currentlyRegistered = IsTaskRegistered();

            Process p = new Process();
            p.StartInfo.FileName = "schtasks";
            p.StartInfo.CreateNoWindow = true;
            p.StartInfo.UseShellExecute = true; 
            p.StartInfo.Verb = "runas";

            if (currentlyRegistered)
            {
                p.StartInfo.Arguments = $"/delete /tn \"{TASK_NAME}\" /f";
                try
                {
                    p.Start();
                    p.WaitForExit();
                    item.Checked = false;
                    ShowToast("Auto-Start Disabled", "Removed from Task Scheduler.");
                }
                catch (Exception ex) { MessageBox.Show("Failed to disable auto-start: " + ex.Message); }
            }
            else
            {
                // 自動起動登録: 遅延を入れていてもOS側でも遅延させるオプション(/delay)はあるが、
                // コード側でSleepを入れたほうが確実なのでコマンドはそのままにする
                p.StartInfo.Arguments = $"/create /tn \"{TASK_NAME}\" /tr \"\\\"{exePath}\\\"\" /sc onlogon /rl highest /f";
                try
                {
                    p.Start();
                    p.WaitForExit();
                    if (p.ExitCode == 0)
                    {
                        item.Checked = true;
                        ShowToast("Auto-Start Enabled", "Registered to Task Scheduler (Admin).");
                    }
                    else
                    {
                        MessageBox.Show("Failed to register task. Exit code: " + p.ExitCode);
                    }
                }
                catch (Exception ex) { MessageBox.Show("Failed to enable auto-start: " + ex.Message); }
            }
        }

        // --- 以下、既存ロジック ---

        static void PrepareBaseIcon()
        {
            string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
            if (File.Exists(icoPath)) trayIcon.Icon = new Icon(icoPath);
            else trayIcon.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        }

        [DllImport("shell32.dll", SetLastError = true)]
        static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string AppID);
        static void SetProcessAumid() { try { SetCurrentProcessExplicitAppUserModelID(APP_ID); } catch { } }

        static void PrepareNotificationImage()
        {
            try {
                string tempPng = Path.Combine(Path.GetTempPath(), "ChrosTouchLogo_v2.png");
                string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
                Icon sourceIcon = File.Exists(icoPath) ? new Icon(icoPath) : Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (sourceIcon != null) {
                    using (Bitmap bmp = sourceIcon.ToBitmap()) { bmp.Save(tempPng, System.Drawing.Imaging.ImageFormat.Png); }
                    notificationPngPath = tempPng;
                    sourceIcon.Dispose();
                }
            } catch { notificationPngPath = null; }
        }

        static void ShowToast(string title, string body)
        {
            var builder = new ToastContentBuilder().AddText(title).AddText(body);
            if (!string.IsNullOrEmpty(notificationPngPath) && File.Exists(notificationPngPath))
                builder.AddAppLogoOverride(new Uri(notificationPngPath), ToastGenericAppLogoCrop.None);
            try { builder.Show(); } catch { }
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool DestroyIcon(IntPtr hIcon);

        static void UpdateTrayIcon()
        {
            if (trayIcon == null) return;
            string status = isConnected ? "Connected" : "Disconnected";
            if (isUsbError) status = "Cable Error";
            string friendly = GetFriendlyName(targetDeviceName);
            string text = $"Chros: {status}\nTarget: {friendly}";
            if (text.Length >= 63) text = text.Substring(0, 60) + "...";
            trayIcon.Text = text;

            Color color = isConnected ? Color.LimeGreen : Color.Red;
            Icon newIcon = CreateStatusIcon(color);
            trayIcon.Icon = newIcon;
            if (currentIconHandle != null) { DestroyIcon(currentIconHandle.Handle); currentIconHandle.Dispose(); }
            currentIconHandle = newIcon;
        }

        static Icon CreateStatusIcon(Color color)
        {
            Icon baseIcon;
            string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
            if (File.Exists(icoPath)) baseIcon = new Icon(icoPath);
            else baseIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;

            using (Bitmap bmp = baseIcon.ToBitmap())
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int size = (int)(bmp.Width * 0.4);
                int x = bmp.Width - size;
                int y = bmp.Height - size;
                using (Brush brush = new SolidBrush(color))
                using (Pen pen = new Pen(Color.White, 2)) {
                    g.FillEllipse(brush, x, y, size, size);
                    g.DrawEllipse(pen, x, y, size, size);
                }
                IntPtr hIcon = bmp.GetHicon();
                using (Icon tempIcon = Icon.FromHandle(hIcon)) {
                    Icon result = (Icon)tempIcon.Clone();
                    DestroyIcon(hIcon);
                    return result;
                }
            }
        }

        static string GetFriendlyName(string rawName) {
            if (string.IsNullOrEmpty(rawName)) return "Unknown";
            return rawName.Replace(@"\\.\DISPLAY", "Display ");
        }

        static void RefreshDisplayMenu(ToolStripMenuItem menu) {
            menu.DropDownItems.Clear();
            foreach (var screen in Screen.AllScreens) {
                var currentScreen = screen;
                string friendly = GetFriendlyName(currentScreen.DeviceName);
                string label = $"{friendly} ({currentScreen.Bounds.Width}x{currentScreen.Bounds.Height})";
                if (currentScreen.Primary) label += " [Primary]";
                ToolStripMenuItem item = new ToolStripMenuItem(label);
                item.Click += (s, e) => {
                    targetScreenBounds = currentScreen.Bounds;
                    targetDeviceName = currentScreen.DeviceName;
                    UpdateTrayIcon();
                    ShowToast("Target Changed", $"Now controlling:\n{GetFriendlyName(targetDeviceName)}");
                };
                if (currentScreen.DeviceName == targetDeviceName) item.Checked = true;
                menu.DropDownItems.Add(item);
            }
        }

        static void ReceiveLoop(CancellationToken token)
        {
            try {
                if (udpServer != null) udpServer.Close();
                udpServer = new UdpClient(8989);
                udpServer.Client.ReceiveTimeout = 1000;
                IPEndPoint remoteEP = new IPEndPoint(IPAddress.Any, 0);

                while (!token.IsCancellationRequested) {
                    try {
                        byte[] data = udpServer.Receive(ref remoteEP);
                        string message = Encoding.UTF8.GetString(data);
                        string[] parts = message.Split(',');
                        if (parts.Length == 3) {
                            int action = int.Parse(parts[0]);
                            float xRatio = float.Parse(parts[1]);
                            float yRatio = float.Parse(parts[2]);
                            lastPacketTime = DateTime.Now;

                            if (action == 9) { // Heartbeat
                                if (!isUsbError && !isConnected) {
                                    isConnected = true;
                                    trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                                }
                            }
                            else if (action == 10) { // Disconnected
                                isConnected = false;
                                trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                            }
                            else if (action == 11) { // Cable Error
                                isConnected = false;
                                isUsbError = true;
                                trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                                if ((DateTime.Now - lastErrorTime).TotalSeconds > 1) ShowToast("Cable Error", "Check HDMI/USB connection.");
                                lastErrorTime = DateTime.Now;
                            }
                            else if (action == 12) { // Connected
                                isUsbError = false;
                                if (!isConnected) {
                                    isConnected = true;
                                    trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                                    ShowToast("Connected", "Chros Display connected.");
                                }
                            }
                            else { // Touch
                                int targetX = targetScreenBounds.X + (int)(xRatio * targetScreenBounds.Width);
                                int targetY = targetScreenBounds.Y + (int)(yRatio * targetScreenBounds.Height);
                                TouchInjector.Inject(action, targetX, targetY);
                            }
                        }
                    } catch (SocketException) { } catch (Exception) { }
                }
            } catch (Exception ex) { MessageBox.Show("UDP Error: " + ex.Message); ExitApp(); }
        }

        static void MonitorConnection(CancellationToken token) {
            while (!token.IsCancellationRequested) {
                if (isConnected && (DateTime.Now - lastPacketTime).TotalSeconds > 3) {
                    isConnected = false;
                    trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                    ShowToast("Connection Lost", "Timeout.");
                }
                Thread.Sleep(1000);
            }
        }

        static void ExitApp() {
            cts?.Cancel();
            udpServer?.Close();
            if (trayIcon != null) trayIcon.Visible = false;
            ToastNotificationManagerCompat.History.Clear();
            Application.Exit();
            Environment.Exit(0);
        }
    }
}