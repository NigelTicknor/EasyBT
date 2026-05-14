using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EasyBT.Services.Windows;

/// <summary>
/// Reads per-device battery levels from the Windows device property store.
/// Windows 10 1809+ populates DEVPKEY_Device_BatteryLevel for HID, BLE (BAS), and
/// classic AVRCP 1.6+ devices that report battery — covers AirPods, recent Sony/Bose,
/// most BLE peripherals. Devices that don't report battery simply won't have the property.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class BluetoothBatteryReader
{
    /// <summary>
    /// Builds a snapshot map from BT MAC address → battery percentage (0..100).
    /// Returns an empty dictionary if SetupAPI is unavailable or no devices report battery.
    /// </summary>
    public static Dictionary<ulong, int> Snapshot()
    {
        var result = new Dictionary<ulong, int>();

        // DIGCF_ALLCLASSES + DIGCF_PRESENT enumerates every device currently present —
        // a single Bluetooth peripheral can appear under multiple device nodes (HIDClass,
        // Bluetooth, AudioEndpoint, etc.) and the battery property may live on any of them,
        // so we walk the whole tree and key by BT address.
        var hDevInfo = NativeMethods.SetupDiGetClassDevs(
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero,
            NativeMethods.DIGCF_PRESENT | NativeMethods.DIGCF_ALLCLASSES);

        if (hDevInfo == new IntPtr(-1))
        {
            return result;
        }

        try
        {
            var data = new NativeMethods.SP_DEVINFO_DATA
            {
                cbSize = (uint)Marshal.SizeOf<NativeMethods.SP_DEVINFO_DATA>(),
            };

            for (uint index = 0; NativeMethods.SetupDiEnumDeviceInfo(hDevInfo, index, ref data); index++)
            {
                if (!TryReadBatteryByte(hDevInfo, ref data, out var battery))
                {
                    continue;
                }

                if (!TryReadBluetoothAddress(hDevInfo, ref data, out var address))
                {
                    continue;
                }

                // Multiple device nodes for the same peripheral can each report battery;
                // they should agree, but if one is the "unknown" sentinel and another is
                // valid, prefer the valid one (already filtered by TryReadBatteryByte).
                result[address] = battery;
            }
        }
        finally
        {
            NativeMethods.SetupDiDestroyDeviceInfoList(hDevInfo);
        }

        return result;
    }

    private static bool TryReadBatteryByte(
        IntPtr hDevInfo,
        ref NativeMethods.SP_DEVINFO_DATA data,
        out int battery)
    {
        battery = 0;
        var key = NativeMethods.DEVPKEY_Device_BatteryLevel;
        var buffer = Marshal.AllocHGlobal(1);
        try
        {
            var ok = NativeMethods.SetupDiGetDeviceProperty(
                hDevInfo,
                ref data,
                ref key,
                out var propType,
                buffer,
                1,
                out _,
                0);

            if (!ok || propType != NativeMethods.DEVPROP_TYPE_BYTE)
            {
                return false;
            }

            var raw = Marshal.ReadByte(buffer);
            // 0xFF is the documented "unknown" sentinel; anything > 100 is similarly bogus.
            if (raw == 0xFF || raw > 100)
            {
                return false;
            }

            battery = raw;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryReadBluetoothAddress(
        IntPtr hDevInfo,
        ref NativeMethods.SP_DEVINFO_DATA data,
        out ulong address)
    {
        address = 0;
        var key = NativeMethods.DEVPKEY_Bluetooth_DeviceAddress;

        // Probe required size (12 hex chars + null = 26 bytes UTF-16, but ask the API).
        NativeMethods.SetupDiGetDeviceProperty(
            hDevInfo,
            ref data,
            ref key,
            out var propType,
            IntPtr.Zero,
            0,
            out var required,
            0);

        if (required == 0 || propType != NativeMethods.DEVPROP_TYPE_STRING)
        {
            return false;
        }

        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            var ok = NativeMethods.SetupDiGetDeviceProperty(
                hDevInfo,
                ref data,
                ref key,
                out propType,
                buffer,
                required,
                out _,
                0);

            if (!ok || propType != NativeMethods.DEVPROP_TYPE_STRING)
            {
                return false;
            }

            var str = Marshal.PtrToStringUni(buffer);
            if (string.IsNullOrEmpty(str))
            {
                return false;
            }

            // Format is a 12-char hex MAC, no separators (e.g. "F4C88AA1B2C3").
            return ulong.TryParse(str, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
