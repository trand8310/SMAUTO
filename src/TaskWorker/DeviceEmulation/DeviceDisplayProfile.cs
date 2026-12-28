using System.Globalization;
using Newtonsoft.Json.Linq;
using TaskWorker.Models;

namespace TaskWorker.DeviceEmulation;

/// <summary>Screen and viewport use CSS pixels; the native window uses Windows DIP.</summary>
public sealed record DeviceDisplayProfile(int ScreenWidth, int ScreenHeight, int AvailableWidth,
    int AvailableHeight, int ViewportWidth, int ViewportHeight, float Dpr, bool Mobile,
    int WindowWidth, int WindowHeight,
    int StatusBarHeight = 0, int AddressBarHeight = 0, int BottomBarHeight = 0, int NavBarHeight = 0,
    bool HasExplicitAvailableSize = false)
{
    public static DeviceDisplayProfile From(TaskConfig config)
    {
        var args = config.TaskArgs ?? new JObject();
        int Read(string name, int fallback) => args.SelectToken("dev." + name)?.Value<int>() ?? fallback;
        int ReadAny(string primary, string secondary, int fallback) =>
            args.SelectToken("dev." + primary)?.Value<int>()
            ?? args.SelectToken("dev." + secondary)?.Value<int>()
            ?? fallback;
        bool mobile = config.Os is 1 or 2;
        bool isIos = config.Os == 2;
        // 与 chromium135_v2 四栏默认高度严格对齐：
        // Android: status=36, address=52, bottom=48, nav=20 -> availHeight = Sh - 56, viewportHeight = Sh - 156
        // iOS:     status=47, address=44, bottom=44, nav=34 -> availHeight = Sh - 81, viewportHeight = Sh - 169
        int status = Read("statusBarHeight", mobile ? (isIos ? 47 : 36) : 0);
        int address = ReadAny("addressBarHeight", "browserToolbarHeight", mobile ? (isIos ? 44 : 52) : 0);
        int bottom = Read("bottomBarHeight", mobile ? (isIos ? 44 : 48) : 0);
        int navigation = ReadAny("navBarHeight", "navigationBarHeight", mobile ? (isIos ? 34 : 20) : 0);
        if (status < 0 || address < 0 || bottom < 0 || navigation < 0)
            throw new ArgumentOutOfRangeException(nameof(config), "System and browser bar heights must be nonnegative CSS pixels.");

        int defaultAvailHeight = config.Sh - (status + navigation);
        int availWidth = Read("availWidth", config.Sw);
        int availHeight = Read("availHeight", defaultAvailHeight);
        bool explicitAvail = args.SelectToken("dev.availWidth") != null || args.SelectToken("dev.availHeight") != null;

        var result = new DeviceDisplayProfile(config.Sw, config.Sh,
            availWidth, availHeight,
            Read("viewportWidth", config.Sw), Read("viewportHeight", config.Sh - status - address - bottom - navigation),
            config.DeviceScale, mobile,
            Read("windowWidth", config.Sw),
            Read("windowHeight", config.Sh),
            status, address, bottom, navigation, explicitAvail);
        if (result.ScreenWidth <= 0 || result.ScreenHeight <= 0 || result.ScreenWidth > 10000000 || result.ScreenHeight > 10000000 || !float.IsFinite(result.Dpr) || result.Dpr <= 0 ||
            result.AvailableWidth <= 0 || result.AvailableWidth > result.ScreenWidth ||
            result.AvailableHeight <= 0 || result.AvailableHeight > result.ScreenHeight ||
            result.ViewportWidth <= 0 || result.ViewportWidth > result.ScreenWidth ||
            result.ViewportHeight <= 0 || result.ViewportHeight > result.ScreenHeight ||
            result.WindowWidth <= 0 || result.WindowHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(config), "Invalid screen, viewport, DPR or window dimensions.");
        return result;
    }


    public string DprArgument => Dpr.ToString(CultureInfo.InvariantCulture);

}
