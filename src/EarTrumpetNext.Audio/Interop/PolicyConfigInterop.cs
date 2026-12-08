using System.Runtime.InteropServices;

namespace EarTrumpetNext.Audio.Interop;

[ComImport]
[Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfig
{
    [PreserveSig]
    int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr ppFormat);

    [PreserveSig]
    int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, out IntPtr ppFormat);

    [PreserveSig]
    int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);

    [PreserveSig]
    int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);

    [PreserveSig]
    int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);

    [PreserveSig]
    int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long pmftPeriod);

    [PreserveSig]
    int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr pMode);

    [PreserveSig]
    int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);

    [PreserveSig]
    int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, ref PropertyKey key, out PropVariant pv);

    [PreserveSig]
    int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, [MarshalAs(UnmanagedType.Bool)] bool bFxStore, ref PropertyKey key, ref PropVariant pv);

    [PreserveSig]
    int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, ERole role);

    [PreserveSig]
    int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [MarshalAs(UnmanagedType.Bool)] bool bVisible);
}

/// <summary>
/// Safe vtable wrapper over Windows.Media.Internal.AudioPolicyConfig for per-app audio endpoint routing
/// on Windows 10 (1803+) and Windows 11.
/// </summary>
internal sealed unsafe class AudioPolicyConfigBridge : IDisposable
{
    private const string ActivatableClassId = "Windows.Media.Internal.AudioPolicyConfig";
    private const string DevInterfaceRenderGuid = "{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const string DeviceIdPrefix = @"\\?\SWD#MMDEVAPI#";

    // IInspectable has 6 vtable entries (QI, AddRef, Release, GetIids, GetRuntimeClassName, GetTrustLevel),
    // followed by 19 methods before SetPersistedDefaultAudioEndpoint.
    private const int SlotSetPersistedDefaultAudioEndpoint = 25;
    private const int SlotGetPersistedDefaultAudioEndpoint = 26;
    private const int SlotClearAllPersistedApplicationDefaultEndpoints = 27;

    private IntPtr _factoryPtr;
    private bool _disposed;

    public bool IsSupported => _factoryPtr != IntPtr.Zero;

    public AudioPolicyConfigBridge()
    {
        TryInitialize();
    }

    private void TryInitialize()
    {
        IntPtr classNameHString = IntPtr.Zero;
        try
        {
            int hr = WindowsCreateString(ActivatableClassId, (uint)ActivatableClassId.Length, out classNameHString);
            if (hr != 0 || classNameHString == IntPtr.Zero)
            {
                return;
            }

            // Try Win11 / Win10 21H2+ IID first
            Guid iid21H2 = CoreAudioGuids.IidAudioPolicyConfig21H2;
            hr = RoGetActivationFactory(classNameHString, ref iid21H2, out _factoryPtr);
            if (hr == 0 && _factoryPtr != IntPtr.Zero)
            {
                return;
            }

            // Fallback to Win10 1803-21H1 IID
            Guid iidDownlevel = CoreAudioGuids.IidAudioPolicyConfigDownlevel;
            hr = RoGetActivationFactory(classNameHString, ref iidDownlevel, out _factoryPtr);
            if (hr != 0)
            {
                _factoryPtr = IntPtr.Zero;
            }
        }
        catch
        {
            _factoryPtr = IntPtr.Zero;
        }
        finally
        {
            if (classNameHString != IntPtr.Zero)
            {
                WindowsDeleteString(classNameHString);
            }
        }
    }

    public bool SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, string? mmDeviceId)
    {
        if (_disposed || _factoryPtr == IntPtr.Zero)
        {
            return false;
        }

        IntPtr hstrDeviceId = IntPtr.Zero;
        try
        {
            if (!string.IsNullOrWhiteSpace(mmDeviceId))
            {
                string winrtDeviceId = $"{DeviceIdPrefix}{mmDeviceId}#{DevInterfaceRenderGuid}";
                int createHr = WindowsCreateString(winrtDeviceId, (uint)winrtDeviceId.Length, out hstrDeviceId);
                if (createHr != 0)
                {
                    return false;
                }
            }

            void** vtable = *(void***)_factoryPtr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, EDataFlow, ERole, IntPtr, int>)vtable[SlotSetPersistedDefaultAudioEndpoint];
            int hr = fn(_factoryPtr, processId, flow, role, hstrDeviceId);
            return hr == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hstrDeviceId != IntPtr.Zero)
            {
                WindowsDeleteString(hstrDeviceId);
            }
        }
    }

    public string? GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role)
    {
        if (_disposed || _factoryPtr == IntPtr.Zero)
        {
            return null;
        }

        IntPtr hstrResult = IntPtr.Zero;
        try
        {
            void** vtable = *(void***)_factoryPtr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, EDataFlow, ERole, out IntPtr, int>)vtable[SlotGetPersistedDefaultAudioEndpoint];
            int hr = fn(_factoryPtr, processId, flow, role, out hstrResult);
            if (hr != 0 || hstrResult == IntPtr.Zero)
            {
                return null;
            }

            IntPtr rawBuffer = WindowsGetStringRawBuffer(hstrResult, out uint length);
            if (rawBuffer == IntPtr.Zero || length == 0)
            {
                return null;
            }

            string raw = Marshal.PtrToStringUni(rawBuffer, (int)length);
            return ExtractMmDeviceId(raw);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hstrResult != IntPtr.Zero)
            {
                WindowsDeleteString(hstrResult);
            }
        }
    }

    public bool ClearAllPersistedEndpoints()
    {
        if (_disposed || _factoryPtr == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            void** vtable = *(void***)_factoryPtr;
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[SlotClearAllPersistedApplicationDefaultEndpoints];
            return fn(_factoryPtr) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? ExtractMmDeviceId(string winrtDeviceId)
    {
        if (string.IsNullOrWhiteSpace(winrtDeviceId))
        {
            return null;
        }

        // Format: \\?\SWD#MMDEVAPI#{0.0.0.00000000}.{guid}#{e6327cad-...}
        int prefixIndex = winrtDeviceId.IndexOf("MMDEVAPI#", StringComparison.OrdinalIgnoreCase);
        if (prefixIndex < 0)
        {
            return winrtDeviceId;
        }

        int start = prefixIndex + "MMDEVAPI#".Length;
        int end = winrtDeviceId.IndexOf('#', start);
        return end > start ? winrtDeviceId[start..end] : winrtDeviceId[start..];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_factoryPtr != IntPtr.Zero)
        {
            Marshal.Release(_factoryPtr);
            _factoryPtr = IntPtr.Zero;
        }
    }

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
