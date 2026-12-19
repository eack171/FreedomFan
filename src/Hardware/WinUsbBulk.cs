using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FanPilot.Hardware;

/// <summary>
/// The Kraken's screen data goes over a separate USB bulk interface that Windows drives with WinUSB
/// (generic WinUSB interface GUID). This opens it and writes to bulk OUT endpoint 0x02.
/// </summary>
public sealed class WinUsbBulk : IDisposable
{
    static Guid WinUsbGuid = new("dee824ef-729b-4a0e-9c14-b7117d33a817");
    const int DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
    const byte OutPipe = 0x02;

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid g, int index, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int size, out int required, IntPtr devInfo);
    [DllImport("setupapi.dll")]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Initialize(SafeFileHandle h, out IntPtr iface);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_Free(IntPtr iface);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_WritePipe(IntPtr iface, byte pipe, byte[] buf, int len, out int written, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    static extern bool WinUsb_SetPipePolicy(IntPtr iface, byte pipe, int policyType, int valueLen, ref int value);

    readonly SafeFileHandle _file;
    readonly IntPtr _usb;

    WinUsbBulk(SafeFileHandle file, IntPtr usb) { _file = file; _usb = usb; }

    /// <summary>Finds the WinUSB interface for the given USB ids. Throws with a readable message if it can't.</summary>
    public static WinUsbBulk Open(int vid, int pid)
    {
        var path = FindPath($"vid_{vid:x4}&pid_{pid:x4}")
            ?? throw new IOException("The Kraken's display connection isn't available to Windows apps. It uses Windows' WinUSB driver, " +
                                     "which NZXT CAM normally sets up when it's installed.");
        var file = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x80 | 0x40000000, IntPtr.Zero);
        if (file.IsInvalid) throw new IOException($"Couldn't open the Kraken's display connection (error {Marshal.GetLastWin32Error()}). Close NZXT CAM.");
        if (!WinUsb_Initialize(file, out var usb))
        {
            int err = Marshal.GetLastWin32Error();
            file.Dispose();
            throw new IOException($"Couldn't start the Kraken's display connection (error {err}).");
        }
        int timeout = 3000;
        WinUsb_SetPipePolicy(usb, OutPipe, 3 /* PIPE_TRANSFER_TIMEOUT */, 4, ref timeout);
        return new WinUsbBulk(file, usb);
    }

    static string? FindPath(string match)
    {
        var set = SetupDiGetClassDevs(ref WinUsbGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
        try
        {
            for (int i = 0; ; i++)
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref WinUsbGuid, i, ref data)) return null;
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                if (size <= 0) continue;
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref data, buf, size, out _, IntPtr.Zero)) continue;
                    var path = Marshal.PtrToStringUni(buf + 4);
                    if (path != null && path.Contains(match, StringComparison.OrdinalIgnoreCase)) return path;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    public void Write(byte[] data)
    {
        if (!WinUsb_WritePipe(_usb, OutPipe, data, data.Length, out int written, IntPtr.Zero) || written != data.Length)
            throw new IOException($"Screen data transfer failed (error {Marshal.GetLastWin32Error()}).");
    }

    public void Dispose()
    {
        WinUsb_Free(_usb);
        _file.Dispose();
    }
}
