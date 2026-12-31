using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>An active Windows audio output (render) endpoint selectable for desktop capture or mic routing.</summary>
public readonly record struct AudioEndpointInfo(
    string Id,
    string Name,
    bool IsDefault,
    bool IsVirtualMicSink);

/// <summary>Enumerates active Windows audio endpoints using Core Audio COM APIs without third-party dependencies.</summary>
public static unsafe class WasapiAudioDevices
{
    private const uint CLSCTX_ALL = 0x17;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const uint STGM_READ = 0;
    private const int eRender = 0;
    private const int eConsole = 0;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public nint p1;
        public nint p2;
    }

    public static bool LooksLikeVirtualMicEndpoint(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return false;
        return friendlyName.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase) ||
               friendlyName.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<AudioEndpointInfo> EnumerateRenderEndpoints()
    {
        var results = new List<AudioEndpointInfo>();
        if (!OperatingSystem.IsWindows()) return results;

        var hrInit = CoInitializeEx(nint.Zero, 0);
        var didInit = hrInit >= 0;
        if (hrInit != 0 && hrInit != 1 && hrInit != RPC_E_CHANGED_MODE)
            return results;

        var clsidEnum = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var iidEnum = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        nint enumerator = nint.Zero;
        try
        {
            if (CoCreateInstance(in clsidEnum, nint.Zero, CLSCTX_ALL, in iidEnum, out enumerator) < 0 || enumerator == nint.Zero)
                return results;

            string? defaultId = null;
            if (GetDefaultAudioEndpoint(enumerator, eRender, eConsole, out var defDev) >= 0 && defDev != nint.Zero)
            {
                try { defaultId = ReadDeviceId(defDev); }
                finally { ReleaseCom(defDev); }
            }

            if (EnumAudioEndpoints(enumerator, eRender, DEVICE_STATE_ACTIVE, out var collection) < 0 || collection == nint.Zero)
                return results;

            try
            {
                if (GetCollectionCount(collection, out var count) < 0) return results;
                for (uint i = 0; i < count; i++)
                {
                    if (GetCollectionItem(collection, i, out var dev) < 0 || dev == nint.Zero)
                        continue;
                    try
                    {
                        var id = ReadDeviceId(dev);
                        var name = ReadFriendlyName(dev);
                        if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                        {
                            var isDef = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                            results.Add(new AudioEndpointInfo(id, name, isDef, LooksLikeVirtualMicEndpoint(name)));
                        }
                    }
                    finally
                    {
                        ReleaseCom(dev);
                    }
                }
            }
            finally
            {
                ReleaseCom(collection);
            }
        }
        finally
        {
            ReleaseCom(enumerator);
            if (didInit) CoUninitialize();
        }
        return results;
    }

    internal static nint OpenRenderDeviceOrDefault(nint enumerator, string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId) &&
            GetDevice(enumerator, deviceId, out var specific) >= 0 && specific != nint.Zero)
        {
            return specific;
        }
        if (GetDefaultAudioEndpoint(enumerator, eRender, eConsole, out var defDev) >= 0)
            return defDev;
        return nint.Zero;
    }

    /// <summary>
    /// Opens ONLY the exact requested render endpoint without falling back to the PC's
    /// default playback speakers. Used for virtual microphone sinks so a failed endpoint
    /// never silently routes the user's voice to desktop/TV speakers.
    /// </summary>
    internal static nint OpenRenderDeviceExact(nint enumerator, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return nint.Zero;
        if (GetDevice(enumerator, deviceId, out var specific) >= 0 && specific != nint.Zero)
            return specific;
        return nint.Zero;
    }

    internal static string? ReadDeviceId(nint device)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, out nint, int>)(*(nint**)device)[5];
        if (fn(device, out var ptr) < 0 || ptr == nint.Zero) return null;
        try { return Marshal.PtrToStringUni(ptr); }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    private static string? ReadFriendlyName(nint device)
    {
        var openFn = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)(*(nint**)device)[4];
        if (openFn(device, STGM_READ, out var props) < 0 || props == nint.Zero) return null;
        try
        {
            var pk = new PROPERTYKEY
            {
                fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
                pid = 14,
            };
            var getVal = (delegate* unmanaged[Stdcall]<nint, PROPERTYKEY*, out PROPVARIANT, int>)(*(nint**)props)[5];
            if (getVal(props, &pk, out var pv) < 0) return null;
            try
            {
                if (pv.vt == 31 && pv.p1 != nint.Zero) // VT_LPWSTR
                    return Marshal.PtrToStringUni(pv.p1);
                return null;
            }
            finally
            {
                _ = PropVariantClear(ref pv);
            }
        }
        finally
        {
            ReleaseCom(props);
        }
    }

    private static int EnumAudioEndpoints(nint enumerator, int dataFlow, uint stateMask, out nint collection)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, uint, out nint, int>)(*(nint**)enumerator)[3];
        return fn(enumerator, dataFlow, stateMask, out collection);
    }

    private static int GetDefaultAudioEndpoint(nint enumerator, int dataFlow, int role, out nint device)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int, out nint, int>)(*(nint**)enumerator)[4];
        return fn(enumerator, dataFlow, role, out device);
    }

    private static int GetDevice(nint enumerator, string pwstrId, out nint device)
    {
        fixed (char* pId = pwstrId)
        {
            var fn = (delegate* unmanaged[Stdcall]<nint, char*, out nint, int>)(*(nint**)enumerator)[5];
            return fn(enumerator, pId, out device);
        }
    }

    private static int GetCollectionCount(nint collection, out uint count)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, out uint, int>)(*(nint**)collection)[3];
        return fn(collection, out count);
    }

    private static int GetCollectionItem(nint collection, uint index, out nint device)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)(*(nint**)collection)[4];
        return fn(collection, index, out device);
    }

    private static void ReleaseCom(nint comPtr)
    {
        if (comPtr == nint.Zero) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)comPtr)[2];
        fn(comPtr);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);
}
