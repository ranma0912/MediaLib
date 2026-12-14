using System.Windows.Forms;

namespace MediaLib.Tray;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var actionArg = args.FirstOrDefault(a => a.StartsWith(ServiceActions.ActionPrefix, StringComparison.OrdinalIgnoreCase));
        if (actionArg != null)
        {
            var action = actionArg[ServiceActions.ActionPrefix.Length..];
            return ServiceActions.Run(action);
        }

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var updateWatcher = new TrayUpdateWatcher();
        updateWatcher.Start();
        try
        {
            Application.Run(new TrayApplicationContext());
        }
        finally { updateWatcher.Stop(); }
        return 0;
    }
}
