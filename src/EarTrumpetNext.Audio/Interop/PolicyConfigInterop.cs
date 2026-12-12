using System.Runtime.InteropServices;
using EarTrumpetNext.Audio.Models;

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

internal readonly record struct PersistedRouteQueryResult(
    PersistedRouteState State,
    string? DeviceId,
    int HResult);

internal interface IAudioPolicyConfigBridge : IDisposable
{
    bool IsSupported { get; }
    int InitHResult { get; }

    int SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, string? mmDeviceId);
    PersistedRouteQueryResult GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role);
    int ClearAllPersistedEndpoints();
}

/// <summary>
/// Safe vtable wrapper over Windows.Media.Internal.AudioPolicyConfig for per-app audio endpoint routing
/// on Windows 10 (1803+) and Windows 11.
/// </summary>
internal sealed unsafe class AudioPolicyConfigBridge : IAudioPolicyConfigBridge
{
    private const string ActivatableClassId = "Windows.Media.Internal.AudioPolicyConfig";
    private const string DevInterfaceRenderGuid = "{e6327cad-dcec-4949-ae8a-991e976a79d2}";
    private const string DeviceIdPrefix = @"\\?\SWD#MMDEVAPI#";

    private const int RoInitMultithreaded = 1;
    private const int SFalse = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const int ErrorNotFoundHr = unchecked((int)0x80070490);
    private const int EFail = unchecked((int)0x80004005);
    private const int ENotImpl = unchecked((int)0x80004001);

    // IInspectable has 6 vtable entries (QI, AddRef, Release, GetIids, GetRuntimeClassName, GetTrustLevel),
    // followed by 19 methods before SetPersistedDefaultAudioEndpoint.
    private const int SlotSetPersistedDefaultAudioEndpoint = 25;
    private const int SlotGetPersistedDefaultAudioEndpoint = 26;
    private const int SlotClearAllPersistedApplicationDefaultEndpoints = 27;

    private readonly object _syncLock = new();
    private IntPtr _factoryPtr;
    private bool _roInitialized;
    private int _roInitThreadId;
    private bool _disposed;

    public bool IsSupported
    {
        get
        {
            lock (_syncLock)
            {
                return !_disposed && _factoryPtr != IntPtr.Zero;
            }
        }
    }

    public int InitHResult { get; private set; }

    public AudioPolicyConfigBridge()
    {
        TryInitialize();
    }

    private void TryInitialize()
    {
        IntPtr classNameHString = IntPtr.Zero;
        try
        {
            int roHr = RoInitialize(RoInitMultithreaded);
            if (roHr == 0 || roHr == SFalse)
            {
                _roInitialized = true;
                _roInitThreadId = Environment.CurrentManagedThreadId;
            }
            else if (roHr != RpcEChangedMode)
            {
                InitHResult = roHr;
                return;
            }

            int hr = WindowsCreateString(ActivatableClassId, (uint)ActivatableClassId.Length, out classNameHString);
            if (hr != 0 || classNameHString == IntPtr.Zero)
            {
                InitHResult = hr != 0 ? hr : EFail;
                return;
            }

            // Try Win11 / Win10 21H2+ IID first
            Guid iid21H2 = CoreAudioGuids.IidAudioPolicyConfig21H2;
            hr = RoGetActivationFactory(classNameHString, ref iid21H2, out _factoryPtr);
            if (hr == 0 && _factoryPtr != IntPtr.Zero)
            {
                InitHResult = 0;
                return;
            }

            // Fallback to Win10 1803-21H1 IID
            Guid iidDownlevel = CoreAudioGuids.IidAudioPolicyConfigDownlevel;
            hr = RoGetActivationFactory(classNameHString, ref iidDownlevel, out _factoryPtr);
            if (hr == 0 && _factoryPtr != IntPtr.Zero)
            {
                InitHResult = 0;
                return;
            }

            _factoryPtr = IntPtr.Zero;
            InitHResult = hr != 0 ? hr : ENotImpl;
        }
        catch (Exception ex)
        {
            _factoryPtr = IntPtr.Zero;
            InitHResult = ex.HResult != 0 ? ex.HResult : EFail;
        }
        finally
        {
            if (classNameHString != IntPtr.Zero)
            {
                WindowsDeleteString(classNameHString);
            }

            if (_factoryPtr == IntPtr.Zero)
            {
                UninitializeRoIfOnInitThread();
            }
        }
    }

    public int SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, string? mmDeviceId)
    {
        IntPtr hstrDeviceId = IntPtr.Zero;
        lock (_syncLock)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero)
            {
                return InitHResult != 0 ? InitHResult : ENotImpl;
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(mmDeviceId))
                {
                    string winrtDeviceId = $"{DeviceIdPrefix}{mmDeviceId}#{DevInterfaceRenderGuid}";
                    int createHr = WindowsCreateString(winrtDeviceId, (uint)winrtDeviceId.Length, out hstrDeviceId);
                    if (createHr != 0)
                    {
                        return createHr;
                    }
                }

                void** vtable = *(void***)_factoryPtr;
                if (vtable == null || vtable[SlotSetPersistedDefaultAudioEndpoint] == null)
                {
                    return ENotImpl;
                }

                var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, EDataFlow, ERole, IntPtr, int>)vtable[SlotSetPersistedDefaultAudioEndpoint];
                return fn(_factoryPtr, processId, flow, role, hstrDeviceId);
            }
            catch (Exception ex)
            {
                return ex.HResult != 0 ? ex.HResult : EFail;
            }
            finally
            {
                if (hstrDeviceId != IntPtr.Zero)
                {
                    WindowsDeleteString(hstrDeviceId);
                }
            }
        }
    }

    public PersistedRouteQueryResult GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role)
    {
        IntPtr hstrResult = IntPtr.Zero;
        lock (_syncLock)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero)
            {
                return new PersistedRouteQueryResult(PersistedRouteState.Unknown, null, InitHResult != 0 ? InitHResult : ENotImpl);
            }

            try
            {
                void** vtable = *(void***)_factoryPtr;
                if (vtable == null || vtable[SlotGetPersistedDefaultAudioEndpoint] == null)
                {
                    return new PersistedRouteQueryResult(PersistedRouteState.Unknown, null, ENotImpl);
                }

                var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, EDataFlow, ERole, out IntPtr, int>)vtable[SlotGetPersistedDefaultAudioEndpoint];
                int hr = fn(_factoryPtr, processId, flow, role, out hstrResult);
                if (hr == ErrorNotFoundHr)
                {
                    return new PersistedRouteQueryResult(PersistedRouteState.SystemDefault, null, hr);
                }

                if (hr != 0)
                {
                    return new PersistedRouteQueryResult(PersistedRouteState.Unknown, null, hr);
                }

                if (hstrResult == IntPtr.Zero)
                {
                    return new PersistedRouteQueryResult(PersistedRouteState.SystemDefault, null, 0);
                }

                IntPtr rawBuffer = WindowsGetStringRawBuffer(hstrResult, out uint length);
                if (rawBuffer == IntPtr.Zero || length == 0)
                {
                    return new PersistedRouteQueryResult(PersistedRouteState.SystemDefault, null, 0);
                }

                string raw = Marshal.PtrToStringUni(rawBuffer, (int)length);
                string? extracted = ExtractMmDeviceId(raw);
                return string.IsNullOrWhiteSpace(extracted)
                    ? new PersistedRouteQueryResult(PersistedRouteState.SystemDefault, null, 0)
                    : new PersistedRouteQueryResult(PersistedRouteState.CustomDevice, extracted, 0);
            }
            catch (Exception ex)
            {
                return new PersistedRouteQueryResult(PersistedRouteState.Unknown, null, ex.HResult != 0 ? ex.HResult : EFail);
            }
            finally
            {
                if (hstrResult != IntPtr.Zero)
                {
                    WindowsDeleteString(hstrResult);
                }
            }
        }
    }

    public int ClearAllPersistedEndpoints()
    {
        lock (_syncLock)
        {
            if (_disposed || _factoryPtr == IntPtr.Zero)
            {
                return InitHResult != 0 ? InitHResult : ENotImpl;
            }

            try
            {
                void** vtable = *(void***)_factoryPtr;
                if (vtable == null || vtable[SlotClearAllPersistedApplicationDefaultEndpoints] == null)
                {
                    return ENotImpl;
                }

                var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[SlotClearAllPersistedApplicationDefaultEndpoints];
                return fn(_factoryPtr);
            }
            catch (Exception ex)
            {
                return ex.HResult != 0 ? ex.HResult : EFail;
            }
        }
    }

    internal static string? ExtractMmDeviceId(string winrtDeviceId)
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

    private void UninitializeRoIfOnInitThread()
    {
        if (!_roInitialized)
        {
            return;
        }

        _roInitialized = false;
        int initThreadId = _roInitThreadId;
        _roInitThreadId = 0;

        if (Environment.CurrentManagedThreadId == initThreadId)
        {
            try
            {
                RoUninitialize();
            }
            catch
            {
                // Ignore
            }
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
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

            UninitializeRoIfOnInitThread();
        }
    }

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
