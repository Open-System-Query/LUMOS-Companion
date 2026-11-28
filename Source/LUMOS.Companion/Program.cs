using Avalonia;

namespace LUMOS.Companion;

internal static class Program
{
    internal static String? InitialHost;
    internal static Int32 InitialPort = DesktopProtocolClient.DefaultPort;
    internal static String? InitialTheme;
    internal static String? SnapshotUiPath;
    internal static String? SnapshotLivePath;

    [STAThread]
    private static Int32 Main(String[] args)
    {
        for (Int32 i = 0; i < args.Length; i++)
        {
            if ((args[i] == "--host" || args[i] == "-h") && i + 1 < args.Length)
            {
                InitialHost = args[++i];
            }
            else if ((args[i] == "--port" || args[i] == "-p") && i + 1 < args.Length && Int32.TryParse(args[++i], out Int32 p))
            {
                InitialPort = Math.Clamp(p, 1, 65535);
            }
            else if ((args[i] == "--theme" || args[i] == "-t") && i + 1 < args.Length)
            {
                InitialTheme = args[++i];
            }
            else if (args[i] == "--snapshot-ui" && i + 1 < args.Length)
            {
                SnapshotUiPath = args[++i];
            }
            else if (args[i] == "--snapshot-live" && i + 1 < args.Length)
            {
                SnapshotLivePath = args[++i];
            }
        }

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .StartWithClassicDesktopLifetime(args);
    }
}
