using Avalonia;

namespace Tidy;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Loc.Init(Settings.Load().Language);
#if LOCAL_TESTS
        if (MacTests.TryRun(args, out int code)) return code;
#endif
        return Build().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder Build() => AppBuilder.Configure<App>().UsePlatformDetect();
}
