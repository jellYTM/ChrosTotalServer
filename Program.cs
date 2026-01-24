#nullable disable

using Microsoft.Toolkit.Uwp.Notifications; // NuGet必須
using System;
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
        // アプリケーション固有ID
        private const string APP_ID = "Chros.TouchServer.App.v1";

        static NotifyIcon trayIcon;
        static bool isConnected = false;
        static bool isUsbError = false; 

        static DateTime lastPacketTime = DateTime.MinValue;
        static DateTime lastErrorTime = DateTime.MinValue;
        static UdpClient udpServer;
        static CancellationTokenSource cts;

        static Rectangle targetScreenBounds;
        static string targetDeviceName = "";
        
        // ★重要: 通知用画像のパス (PNG変換後)
        static string notificationPngPath;

        // 現在表示中のアイコンハンドル (破棄用)
        static Icon currentIconHandle;

        [STAThread]
        static void Main()
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 1. AUMID登録
            SetProcessAumid();

            // 2. タッチ注入初期化
            NativeMethods.InitializeTouchInjection(10, 1);

            // 3. 通知用画像の準備 (icon.ico -> logo.png 変換)
            PrepareNotificationImage();

            var screen = Screen.AllScreens.FirstOrDefault(s => !s.Primary) ?? Screen.PrimaryScreen;
            targetScreenBounds = screen.Bounds;
            targetDeviceName = screen.DeviceName;

            // --- トレイアイコン初期化 ---
            trayIcon = new NotifyIcon();
            trayIcon.Visible = true;
            
            // コンテキストメニュー
            ContextMenuStrip contextMenu = new ContextMenuStrip();
            ToolStripMenuItem displayMenu = new ToolStripMenuItem("Select Target Display");
            contextMenu.Items.Add(displayMenu);
            displayMenu.DropDownOpening += (s, e) => RefreshDisplayMenu(displayMenu);
            contextMenu.Items.Add(new ToolStripSeparator());
            contextMenu.Items.Add("Exit", null, (s, e) => ExitApp());
            trayIcon.ContextMenuStrip = contextMenu;

            // 初期状態の反映
            UpdateTrayIcon();

            // サーバー開始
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

        // --- AUMID登録 ---
        [DllImport("shell32.dll", SetLastError = true)]
        static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string AppID);

        static void SetProcessAumid()
        {
            try { SetCurrentProcessExplicitAppUserModelID(APP_ID); } catch { }
        }

        // --- 通知用画像の準備 (ICO -> PNG変換) ---
        static void PrepareNotificationImage()
        {
            try
            {
                // 一時フォルダに PNG として保存するパスを作成
                string tempPng = Path.Combine(Path.GetTempPath(), "ChrosTouchLogo_v2.png");
                
                // icon.ico を探す (exeの隣にある前提)
                string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
                
                Icon sourceIcon;
                if (File.Exists(icoPath))
                {
                    sourceIcon = new Icon(icoPath);
                }
                else
                {
                    // なければexeから抽出
                    sourceIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                }

                if (sourceIcon != null)
                {
                    using (Bitmap bmp = sourceIcon.ToBitmap())
                    {
                        // ★重要: Windows通知はPNGしか受け付けないためPNGで保存
                        bmp.Save(tempPng, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    notificationPngPath = tempPng; // パスを記憶
                    sourceIcon.Dispose();
                }
            }
            catch (Exception ex)
            {
                // 失敗したらnullにしておく(デフォルト動作になる)
                System.Diagnostics.Debug.WriteLine("Image Prep Failed: " + ex.Message);
                notificationPngPath = null;
            }
        }

        // --- トースト通知の発行 ---
        static void ShowToast(string title, string body)
        {
            var builder = new ToastContentBuilder()
                .AddText(title)
                .AddText(body);

            // ★PNG画像をアイコンとして強制指定
            if (!string.IsNullOrEmpty(notificationPngPath) && File.Exists(notificationPngPath))
            {
                // URI形式で指定 ("file:///" をつけるとより確実)
                Uri imageUri = new Uri(notificationPngPath);
                
                // AppLogoOverride: これが通知アイコンになります
                // Crop.None にすると四角いまま、Circleにすると丸く切り抜かれます
                builder.AddAppLogoOverride(imageUri, ToastGenericAppLogoCrop.None);
            }

            try { builder.Show(); } catch { }
        }

        // --- 安全なアイコン生成 (GDIリーク防止) ---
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
            
            // Invoke不要 (STAThread)
            trayIcon.Text = text;

            Color color = isConnected ? Color.LimeGreen : Color.Red;
            Icon newIcon = CreateStatusIcon(color);

            trayIcon.Icon = newIcon;

            if (currentIconHandle != null)
            {
                DestroyIcon(currentIconHandle.Handle);
                currentIconHandle.Dispose();
            }
            currentIconHandle = newIcon;
        }

        static Icon CreateStatusIcon(Color color)
        {
            // ベースのアイコンを取得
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
                using (Pen pen = new Pen(Color.White, 2))
                {
                    g.FillEllipse(brush, x, y, size, size);
                    g.DrawEllipse(pen, x, y, size, size);
                }

                IntPtr hIcon = bmp.GetHicon();
                using (Icon tempIcon = Icon.FromHandle(hIcon))
                {
                    Icon result = (Icon)tempIcon.Clone();
                    DestroyIcon(hIcon);
                    return result;
                }
            }
        }

        static string GetFriendlyName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return "Unknown";
            return rawName.Replace(@"\\.\DISPLAY", "Display ");
        }

        static void RefreshDisplayMenu(ToolStripMenuItem menu)
        {
            menu.DropDownItems.Clear();
            foreach (var screen in Screen.AllScreens)
            {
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
            try
            {
                if (udpServer != null) udpServer.Close();
                udpServer = new UdpClient(8989);
                udpServer.Client.ReceiveTimeout = 1000;
                IPEndPoint remoteEP = new IPEndPoint(IPAddress.Any, 0);

                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        byte[] data = udpServer.Receive(ref remoteEP);
                        string message = Encoding.UTF8.GetString(data);
                        string[] parts = message.Split(',');

                        if (parts.Length == 3)
                        {
                            int action = int.Parse(parts[0]);
                            float xRatio = float.Parse(parts[1]);
                            float yRatio = float.Parse(parts[2]);

                            lastPacketTime = DateTime.Now;

                            if (action == 9) // Heartbeat
                            {
                                if (!isUsbError)
                                {
                                    if (!isConnected) { 
                                        isConnected = true; 
                                        trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                                    }
                                }
                            }
                            else if (action == 10) // Disconnected
                            {
                                isConnected = false;
                                trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                                
                                if ((DateTime.Now - lastErrorTime).TotalSeconds > 1)
                                    ShowToast("Disconnected", "Chros Display closed.");
                            }
                            else if (action == 11) // Cable Error
                            {
                                isConnected = false;
                                isUsbError = true;
                                trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });

                                lastErrorTime = DateTime.Now;
                                ShowToast("Cable Error", "Check HDMI/USB connection.");
                            }
                            else if (action == 12) // Connected
                            {
                                isUsbError = false;
                                if (!isConnected) {
                                    isConnected = true;
                                    trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                                    ShowToast("Connected", "Chros Display connected.");
                                }
                            }
                            else // Touch
                            {
                                int targetX = targetScreenBounds.X + (int)(xRatio * targetScreenBounds.Width);
                                int targetY = targetScreenBounds.Y + (int)(yRatio * targetScreenBounds.Height);
                                TouchInjector.Inject(action, targetX, targetY);
                            }
                        }
                    }
                    catch (SocketException) { } 
                    catch (Exception) { }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("UDP Error: " + ex.Message);
                ExitApp();
            }
        }

        static void MonitorConnection(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                if (isConnected && (DateTime.Now - lastPacketTime).TotalSeconds > 3)
                {
                    isConnected = false;
                    trayIcon.ContextMenuStrip.Invoke((MethodInvoker)delegate { UpdateTrayIcon(); });
                    ShowToast("Connection Lost", "Timeout.");
                }
                Thread.Sleep(1000);
            }
        }

        static void ExitApp()
        {
            cts?.Cancel();
            udpServer?.Close();
            if (trayIcon != null) trayIcon.Visible = false;
            ToastNotificationManagerCompat.History.Clear(); 
            Application.Exit();
            Environment.Exit(0);
        }
    }
}