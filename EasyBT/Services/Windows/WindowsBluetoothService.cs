using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using EasyBT.Models;

namespace EasyBT.Services.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsBluetoothService : IBluetoothService
{
    private readonly SemaphoreSlim _toggleGate = new(1, 1);

    public Task<IReadOnlyList<BluetoothDeviceInfo>> GetPairedDevicesAsync(CancellationToken ct = default)
        => Task.Run<IReadOnlyList<BluetoothDeviceInfo>>(() => EnumerateDevices(), ct);

    public Task ConnectAsync(ulong address, CancellationToken ct = default)
        => SetServiceStateAsync(address, NativeMethods.BLUETOOTH_SERVICE_ENABLE, ct);

    public Task DisconnectAsync(ulong address, CancellationToken ct = default)
        => SetServiceStateAsync(address, NativeMethods.BLUETOOTH_SERVICE_DISABLE, ct);

    private static List<BluetoothDeviceInfo> EnumerateDevices()
    {
        var devices = new List<BluetoothDeviceInfo>();

        var searchParams = new NativeMethods.BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
            fReturnAuthenticated = true,
            fReturnRemembered = true,
            fReturnConnected = true,
            fReturnUnknown = false,
            fIssueInquiry = false,
            cTimeoutMultiplier = 0,
            hRadio = IntPtr.Zero,
        };

        var info = new NativeMethods.BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_INFO>(),
        };

        var handle = NativeMethods.BluetoothFindFirstDevice(ref searchParams, ref info);
        if (handle == IntPtr.Zero)
        {
            // No devices, or no local radio. Either way: empty list.
            return devices;
        }

        try
        {
            do
            {
                devices.Add(new BluetoothDeviceInfo(
                    info.Address,
                    string.IsNullOrWhiteSpace(info.szName) ? FormatAddress(info.Address) : info.szName,
                    info.fConnected));

                info = new NativeMethods.BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_INFO>(),
                };
            }
            while (NativeMethods.BluetoothFindNextDevice(handle, ref info));
        }
        finally
        {
            NativeMethods.BluetoothFindDeviceClose(handle);
        }

        return devices;
    }

    private async Task SetServiceStateAsync(ulong address, uint flag, CancellationToken ct)
    {
        await _toggleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => SetServiceState(address, flag), ct).ConfigureAwait(false);
        }
        finally
        {
            _toggleGate.Release();
        }
    }

    private static void SetServiceState(ulong address, uint flag)
    {
        if (!TryFindDevice(address, out var info))
        {
            return;
        }

        foreach (var guid in BluetoothServiceGuids.AudioServices)
        {
            var serviceGuid = guid;
            var result = NativeMethods.BluetoothSetServiceState(IntPtr.Zero, ref info, ref serviceGuid, flag);
            if (result is NativeMethods.ERROR_SUCCESS or NativeMethods.ERROR_SERVICE_DOES_NOT_EXIST)
            {
                continue;
            }

            throw new Win32Exception((int)result);
        }
    }

    private static bool TryFindDevice(ulong address, out NativeMethods.BLUETOOTH_DEVICE_INFO info)
    {
        var searchParams = new NativeMethods.BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
            fReturnAuthenticated = true,
            fReturnRemembered = true,
            fReturnConnected = true,
            fReturnUnknown = false,
            fIssueInquiry = false,
            cTimeoutMultiplier = 0,
            hRadio = IntPtr.Zero,
        };

        info = new NativeMethods.BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_INFO>(),
        };

        var handle = NativeMethods.BluetoothFindFirstDevice(ref searchParams, ref info);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            do
            {
                if (info.Address == address)
                {
                    return true;
                }

                info = new NativeMethods.BLUETOOTH_DEVICE_INFO
                {
                    dwSize = (uint)Marshal.SizeOf<NativeMethods.BLUETOOTH_DEVICE_INFO>(),
                };
            }
            while (NativeMethods.BluetoothFindNextDevice(handle, ref info));
        }
        finally
        {
            NativeMethods.BluetoothFindDeviceClose(handle);
        }

        return false;
    }

    private static string FormatAddress(ulong address)
        => $"{(address >> 40) & 0xFF:X2}:{(address >> 32) & 0xFF:X2}:{(address >> 24) & 0xFF:X2}:{(address >> 16) & 0xFF:X2}:{(address >> 8) & 0xFF:X2}:{address & 0xFF:X2}";
}
