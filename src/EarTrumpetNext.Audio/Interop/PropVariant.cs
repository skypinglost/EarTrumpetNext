using System.Runtime.InteropServices;

namespace EarTrumpetNext.Audio.Interop;

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant : IDisposable
{
    private const ushort VtEmpty = 0;
    private const ushort VtLpwstr = 31;

    [FieldOffset(0)]
    public ushort Vt;

    [FieldOffset(2)]
    public ushort Reserved1;

    [FieldOffset(4)]
    public ushort Reserved2;

    [FieldOffset(6)]
    public ushort Reserved3;

    [FieldOffset(8)]
    public IntPtr PointerValue;

    public string? GetString()
    {
        if (Vt == VtLpwstr && PointerValue != IntPtr.Zero)
        {
            return Marshal.PtrToStringUni(PointerValue);
        }

        return null;
    }

    public void Dispose()
    {
        if (Vt != VtEmpty)
        {
            PropVariantClear(ref this);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);
}
