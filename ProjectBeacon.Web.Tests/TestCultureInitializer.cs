using System.Globalization;
using System.Runtime.CompilerServices;

namespace ProjectBeacon.Web.Tests;

// The render tests assert English resource strings; CI runners are en but dev
// machines may not be. Setting the process-wide default at module init means
// every thread the test harness creates afterwards — including pool threads
// used by async continuations — inherits en. The render-test base additionally
// pins the current thread and restores the previous culture in DisposeAsync.
public static class TestCultureInitializer
{
    [ModuleInitializer]
    public static void PinCulture()
    {
        var culture = new CultureInfo("en");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }
}