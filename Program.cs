using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Forms;
using System.Drawing;
using System.Net.NetworkInformation;

class Program
{
    static int Port = 8989;

    [DllImport("kernel32.dll")]
    static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("shcore.dll")]
    static extern int SetProcessDpiAwareness(int processDpiAwareness);

    const int SW_HIDE = 0;
    const int PROCESS_PER_MONITOR_DPI_AWARE = 2;

    static NotifyIcon trayIcon = null!;
    static Screen targetScreen = null!;
    static Control marshaler = new Control();
    
    // 状態管理
    static bool isConnected = false; 
    static Icon iconGreen = null!;
    static Icon iconRed = null!;
    static string currentIpAddress = "";
    
    // 最終パケット受信時刻
    static DateTime lastPacketTime = DateTime.MinValue;

    static CancellationTokenSource? cts;
    static Task? listenerTask;
    static Task? monitorTask;

    [STAThread]
    static void Main(string[] args)
    {
        try { SetProcessDpiAwareness(PROCESS_PER_MONITOR_DPI_AWARE); } catch { }
        Console.Title = "Chros Touch Server (Initializing...)";

        marshaler.CreateControl();
        iconGreen = CreateStatusIcon(Color.LimeGreen);
        iconRed = CreateStatusIcon(Color.Red);

        if (!NativeMethods.InitializeTouchInjection(10, 1)) 
        {
            Console.WriteLine("Error: 管理者権限が必要です。");
            Console.ReadLine();
            return;
        }

        currentIpAddress = GetLocalIPAddress();

        var screens = Screen.AllScreens;
        int targetIndex = 0;
        if (screens.Length > 1)
        {
            Console.WriteLine("=== Chros Touch Server ===");
            for (int i = 0; i < screens.Length; i++)
            {
                string type = screens[i].Primary ? "[Main]" : "[Sub]";
                Console.WriteLine($" {i}: {type} {screens[i].Bounds.Width}x{screens[i].Bounds.Height}");
            }
            Console.Write("Input Target Monitor ID > ");
            string input = Console.ReadLine() ?? ""; 
            int.TryParse(input, out targetIndex);
        }
        targetScreen = screens[targetIndex < screens.Length ? targetIndex : 0];

        Console.Clear();
        Console.WriteLine("=== Chros Touch Server ===");
        Console.WriteLine($"Target: {targetIndex}, IP: {currentIpAddress}");
        Console.WriteLine("\n[Waiting] Chros Display からの接続を待機中...");

        NetworkChange.NetworkAddressChanged += new NetworkAddressChangedEventHandler(AddressChangedCallback);

        StartListenerTask();

        while (!isConnected)
        {
            Thread.Sleep(100);
            if (Environment.HasShutdownStarted) return;
        }

        Console.WriteLine("\n[Connected] 2秒後に常駐モードへ移行します。");
        Thread.Sleep(2000);

        var handle = GetConsoleWindow();
        ShowWindow(handle, SW_HIDE);

        SetupTrayIcon();

        Application.Run(); 
    }

    static void StartListenerTask()
    {
        if (cts != null)
        {
            cts.Cancel();
            try { listenerTask?.Wait(); } catch {}
            try { monitorTask?.Wait(); } catch {}
            cts.Dispose();
        }

        cts = new CancellationTokenSource();
        listenerTask = Task.Run(() => StartUdpListener(cts.Token));
        // ★復活: ハートビート監視タスク開始
        monitorTask = Task.Run(() => MonitorConnection(cts.Token));
    }

    static void AddressChangedCallback(object? sender, EventArgs e)
    {
        Thread.Sleep(1000);
        string newIp = GetLocalIPAddress();
        
        marshaler.BeginInvoke(new Action(() => {
            if (newIp != currentIpAddress)
            {
                currentIpAddress = newIp;
                // Windows側のIPが変わった/切れた -> 即赤
                isConnected = false;
                if (trayIcon != null)
                {
                    UpdateTrayIcon();
                    trayIcon.ShowBalloonTip(3000, "Network Changed", "Windows network/IP changed.", ToolTipIcon.Warning);
                }
                StartListenerTask();
            }
        }));
    }

    // ★復活: Chromebookの沈黙(Wi-Fi切断)を検知
    static void MonitorConnection(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (isConnected)
            {
                // 3秒以上パケットが来ない = 相手の通信が途絶えた
                if ((DateTime.Now - lastPacketTime).TotalSeconds > 3)
                {
                    isConnected = false;
                    marshaler.BeginInvoke(new Action(() => {
                        UpdateTrayIcon();
                        trayIcon?.ShowBalloonTip(3000, "Connection Lost", "Signal from Chros Display lost (Timeout).", ToolTipIcon.Warning);
                    }));
                }
            }
            Thread.Sleep(1000);
        }
    }

    static string GetLocalIPAddress()
    {
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork) return ip.ToString();
            }
        }
        catch { }
        return "Unknown";
    }

    static void StartUdpListener(CancellationToken token)
    {
        UdpClient? udpServer = null;
        try
        {
            udpServer = new UdpClient(Port);
            IPEndPoint remoteEP = new IPEndPoint(IPAddress.Any, Port);

            while (!token.IsCancellationRequested)
            {
                if (udpServer.Available > 0)
                {
                    var data = udpServer.Receive(ref remoteEP);
                    
                    // パケット受信時は常に時刻更新 (Action 9 Heartbeat もここで更新される)
                    lastPacketTime = DateTime.Now;

                    if (!isConnected)
                    {
                         isConnected = true;
                         if (trayIcon != null) marshaler.BeginInvoke(new Action(() => UpdateTrayIcon()));
                    }

                    var message = Encoding.ASCII.GetString(data);
                    var parts = message.Split(',');
                    
                    if (parts.Length == 3)
                    {
                        if (int.TryParse(parts[0], out int action) &&
                            float.TryParse(parts[1], out float normX) &&
                            float.TryParse(parts[2], out float normY))
                        {
                            // 9: Heartbeat -> 時刻更新だけしてスキップ
                            if (action == 9) continue;

                            // 10: Explicit Disconnect (User Closed App)
                            if (action == 10)
                            {
                                isConnected = false;
                                marshaler.BeginInvoke(new Action(() => {
                                    UpdateTrayIcon();
                                    trayIcon?.ShowBalloonTip(3000, "Disconnected", "Chros Display closed or paused.", ToolTipIcon.Info);
                                }));
                                continue;
                            }

                            // 11: Cable Lost
                            if (action == 11)
                            {
                                isConnected = false;
                                marshaler.BeginInvoke(new Action(() => {
                                    UpdateTrayIcon();
                                    trayIcon?.ShowBalloonTip(3000, "Connection Error", "Cable Connection Lost", ToolTipIcon.Warning);
                                }));
                                continue;
                            }
                            
                            // 12: Connected (Explicit Start)
                            if (action == 12)
                            {
                                isConnected = true;
                                marshaler.BeginInvoke(new Action(() => UpdateTrayIcon()));
                                continue;
                            }

                            // Touch Event (0, 1, 2)
                            int screenX = targetScreen.Bounds.Left + (int)(targetScreen.Bounds.Width * normX);
                            int screenY = targetScreen.Bounds.Top + (int)(targetScreen.Bounds.Height * normY);
                            TouchInjector.Inject(action, screenX, screenY);
                        }
                    }
                }
                else
                {
                    Thread.Sleep(1);
                }
            }
        }
        catch { }
        finally { udpServer?.Close(); }
    }

    static void UpdateTrayIcon()
    {
        if (trayIcon == null) return;

        if (isConnected)
        {
            trayIcon.Icon = iconGreen;
            trayIcon.Text = $"Chros Touch: Active - {currentIpAddress}";
        }
        else
        {
            trayIcon.Icon = iconRed;
            trayIcon.Text = "Chros Touch: Disconnected";
        }
    }

    static void SetupTrayIcon()
    {
        trayIcon = new NotifyIcon();
        isConnected = true;
        // 初期状態はタイムアウトしないように現在時刻セット
        lastPacketTime = DateTime.Now;
        UpdateTrayIcon();
        trayIcon.Visible = true;

        ContextMenuStrip menu = new ContextMenuStrip();
        ToolStripMenuItem ipItem = new ToolStripMenuItem("Status / IP Check");
        ipItem.Click += (s, e) => {
             MessageBox.Show($"Server IP: {currentIpAddress}\nPort: {Port}\nStatus: {(isConnected ? "Active (Green)" : "Disconnected (Red)")}", "Chros Touch Server Status");
        };
        menu.Items.Add(ipItem);
        menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (s, e) => {
            trayIcon.Visible = false;
            Environment.Exit(0);
        };
        menu.Items.Add(exitItem);
        trayIcon.ContextMenuStrip = menu;
    }

    static Icon CreateStatusIcon(Color color)
    {
        using (Bitmap bmp = new Bitmap(16, 16))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (Brush brush = new SolidBrush(color))
            {
                g.FillEllipse(brush, 1, 1, 14, 14);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}