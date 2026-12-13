using System.Diagnostics;
using System.Drawing;
using System.ServiceProcess;
using System.Text.Json;
using System.Windows.Forms;

namespace MediaLib.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _startItem;
    private readonly ToolStripMenuItem _stopItem;
    private readonly ToolStripMenuItem _restartItem;
    private readonly ToolStripMenuItem _openConsoleItem;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly Icon _runningIcon;
    private readonly Icon _stoppedIcon;

    public TrayApplicationContext()
    {
        _runningIcon = LoadIcon("MediaLib.Tray.blue.ico");
        _stoppedIcon = LoadIcon("MediaLib.Tray.bw.ico");

        _startItem = new ToolStripMenuItem("启动服务");
        _stopItem = new ToolStripMenuItem("停止服务");
        _restartItem = new ToolStripMenuItem("重启服务");
        _openConsoleItem = new ToolStripMenuItem("打开控制台");
        var exitItem = new ToolStripMenuItem("退出托盘");

        _startItem.Click += (sender, e) => InvokeAction("start");
        _stopItem.Click += (sender, e) => InvokeAction("stop");
        _restartItem.Click += (sender, e) => InvokeAction("restart");
        _openConsoleItem.Click += (sender, e) => OpenConsole();
        exitItem.Click += (sender, e) => Application.Exit();

        _menu = new ContextMenuStrip();
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _startItem,
            _stopItem,
            _restartItem,
            new ToolStripSeparator(),
            _openConsoleItem,
            exitItem
        });

        _tray = new NotifyIcon
        {
            Icon = _stoppedIcon,
            Text = "MediaLib 服务",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _tray.DoubleClick += (sender, e) => OpenConsole();

        _timer = new System.Windows.Forms.Timer { Interval = 2000 };
        _timer.Tick += (sender, e) => UpdateState();
        _timer.Start();
        UpdateState();
    }

    private static Icon LoadIcon(string resourceName)
    {
        using var stream = typeof(TrayApplicationContext).Assembly.GetManifestResourceStream(resourceName);
        if (stream == null) throw new InvalidOperationException($"缺少嵌入图标资源：{resourceName}");
        return new Icon(stream);
    }

    private void UpdateState()
    {
        ServiceControllerStatus? status = null;
        try
        {
            using var controller = new ServiceController(ServiceActions.ServiceName);
            status = controller.Status;
        }
        catch (Exception)
        {
            // 服务未安装或当前账户无查询权限：按不可用处理，图标保持停止态。
        }

        if (status == null)
        {
            _tray.Icon = _stoppedIcon;
            _tray.Text = "MediaLib 服务不可用";
            _startItem.Enabled = false;
            _stopItem.Enabled = false;
            _restartItem.Enabled = false;
            return;
        }

        var running = status == ServiceControllerStatus.Running;
        _tray.Icon = running ? _runningIcon : _stoppedIcon;
        _tray.Text = running ? "MediaLib 服务运行中" : $"MediaLib 服务已停止（{status}）";
        _startItem.Enabled = status == ServiceControllerStatus.Stopped;
        _stopItem.Enabled = running;
        _restartItem.Enabled = running;
    }

    private static void InvokeAction(string action)
    {
        ServiceActions.Run(action);
    }

    private static void OpenConsole()
    {
        var url = ResolveConsoleUrl();
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开浏览器：{ex.Message}", "MediaLib 托盘", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string ResolveConsoleUrl()
    {
        var configured = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
        if (string.IsNullOrWhiteSpace(configured))
        {
            var settingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (File.Exists(settingsPath))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(settingsPath));
                    if (json.RootElement.TryGetProperty("Kestrel", out var kestrel) &&
                        kestrel.TryGetProperty("Endpoints", out var endpoints) &&
                        endpoints.TryGetProperty("Http", out var http) &&
                        http.TryGetProperty("Url", out var urlElement))
                    {
                        configured = urlElement.GetString();
                    }
                }
                catch (Exception)
                {
                    // 配置不可读时回退到默认地址。
                }
            }
        }

        var candidate = (configured ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                 u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return "http://127.0.0.1:5080";

        // 监听地址 0.0.0.0 / * / + / [::] 是服务端绑定用法，浏览器需改用本机回环地址。
        var host = uri.Host is "0.0.0.0" or "*" or "+" or "::" or "[::]" ? "127.0.0.1" : uri.Host;
        return new UriBuilder(uri.Scheme, host, uri.Port).Uri.ToString().TrimEnd('/');
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _menu.Dispose();
            _runningIcon.Dispose();
            _stoppedIcon.Dispose();
        }
        base.Dispose(disposing);
    }
}
