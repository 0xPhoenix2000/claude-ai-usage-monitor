using System.Runtime.InteropServices;
using Microsoft.Windows.Widgets.Providers;
using WinRT;

namespace ClaudeAIUsageWidget;

// The Widgets board starts this exe with -RegisterProcessAsComServer and then
// asks COM for our WidgetProvider class. We stay alive until no widgets remain.
static class Program
{
    public static readonly ManualResetEvent Exit = new(false);

    [DllImport("ole32.dll")]
    static extern int CoRegisterClassObject(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rclsid,
        [MarshalAs(UnmanagedType.IUnknown)] object pUnk,
        uint dwClsContext, uint flags, out uint lpdwRegister);

    [DllImport("ole32.dll")]
    static extern int CoRevokeClassObject(uint dwRegister);

    const uint CLSCTX_LOCAL_SERVER = 0x4;
    const uint REGCLS_MULTIPLEUSE = 1;

    [MTAThread]
    static void Main(string[] args)
    {
        Log.Write("started " + string.Join(' ', args));
        ComWrappersSupport.InitializeComWrappers();

        if (args.Length > 0 && args[0] == "-RegisterProcessAsComServer")
        {
            int hr = CoRegisterClassObject(typeof(WidgetProvider).GUID,
                new WidgetProviderFactory<WidgetProvider>(),
                CLSCTX_LOCAL_SERVER, REGCLS_MULTIPLEUSE, out uint cookie);
            Log.Write("CoRegisterClassObject hr=0x" + hr.ToString("X8"));
            Exit.WaitOne();
            CoRevokeClassObject(cookie);
        }
        Log.Write("exiting");
    }
}

[ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject);
    [PreserveSig] int LockServer(bool fLock);
}

[ComVisible(true)]
class WidgetProviderFactory<T> : IClassFactory where T : IWidgetProvider, new()
{
    const int CLASS_E_NOAGGREGATION = -2147221232;
    const int E_NOINTERFACE = -2147467262;
    static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");

    public int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject)
    {
        ppvObject = IntPtr.Zero;
        if (pUnkOuter != IntPtr.Zero) return CLASS_E_NOAGGREGATION;
        if (riid == typeof(T).GUID || riid == IID_IUnknown)
        {
            ppvObject = MarshalInspectable<IWidgetProvider>.FromManaged(new T());
            return 0;
        }
        return E_NOINTERFACE;
    }

    public int LockServer(bool fLock) => 0;
}

// Small diagnostic log next to the exe (no secrets are ever written).
static class Log
{
    static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClaudeAIUsageWidget", "widget.log");

    public static void Write(string line)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.AppendAllText(Path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + line + Environment.NewLine);
        }
        catch { }
    }
}
