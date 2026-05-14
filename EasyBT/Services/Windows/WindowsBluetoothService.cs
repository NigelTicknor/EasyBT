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

        // Read battery once per refresh — the SetupAPI walk is the expensive part of the
        // operation, doing it per-device would be O(n²).
        var batteryByAddress = BluetoothBatteryReader.Snapshot();

        try
        {
            do
            {
                batteryByAddress.TryGetValue(info.Address, out var battery);
                int? batteryNullable = battery > 0 ? battery : null;

                devices.Add(new BluetoothDeviceInfo(
                    info.Address,
                    string.IsNullOrWhiteSpace(info.szName) ? FormatAddress(info.Address) : info.szName,
                    info.fConnected,
                    batteryNullable));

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
            if (!TryFindDevice(address, out var info))
            {
                return;
            }

            // For disable: only touch services actually installed on the device — usually 1–2 of the 4.
            // For enable: try them all (an enable on a not-yet-installed profile is what registers it),
            // EXCEPT we skip profiles whose corresponding Windows audio endpoint the user has disabled.
            // Calling ENABLE on HFP/HSP for a device whose Headset endpoints are disabled re-attaches
            // those services and triggers Windows' PnP arrival path, which clobbers the user's
            // persisted Disabled state and flips the endpoints back to Active.
            Guid[] targets;
            if (flag == NativeMethods.BLUETOOTH_SERVICE_DISABLE)
            {
                targets = GetInstalledAudioServices(info);
            }
            else
            {
                var suppressed = AudioEndpointInspector.GetDisabledProfilesFor(address, info.szName ?? string.Empty);
                targets = FilterByEndpointState(BluetoothServiceGuids.AudioServices, suppressed);
            }

            if (targets.Length == 0)
            {
                return;
            }

            // Fan out in parallel — Windows blocks per-call until each profile actually attaches/detaches,
            // so serialising 4 of these is what made disconnect ~10 s.
            var tasks = new Task[targets.Length];
            for (var i = 0; i < targets.Length; i++)
            {
                var guid = targets[i];
                var infoCopy = info; // each thread gets its own struct — ref-marshalled, must not alias.
                tasks[i] = Task.Run(() => SetSingleServiceState(infoCopy, guid, flag), ct);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            _toggleGate.Release();
        }
    }

    private static void SetSingleServiceState(NativeMethods.BLUETOOTH_DEVICE_INFO info, Guid serviceGuid, uint flag)
    {
        var guid = serviceGuid;
        var result = NativeMethods.BluetoothSetServiceState(IntPtr.Zero, ref info, ref guid, flag);
        if (result is NativeMethods.ERROR_SUCCESS or NativeMethods.ERROR_SERVICE_DOES_NOT_EXIST)
        {
            return;
        }

        throw new Win32Exception((int)result);
    }

    private static Guid[] FilterByEndpointState(Guid[] services, AudioProfileSuppression suppressed)
    {
        if (suppressed == AudioProfileSuppression.None)
        {
            return services;
        }

        var skipHeadphones = (suppressed & AudioProfileSuppression.HeadphonesDisabled) != 0;
        var skipHeadset    = (suppressed & AudioProfileSuppression.HeadsetDisabled) != 0;

        var kept = new List<Guid>(services.Length);
        foreach (var g in services)
        {
            if (skipHeadphones && BluetoothServiceGuids.IsHeadphonesProfile(g)) continue;
            if (skipHeadset && BluetoothServiceGuids.IsHeadsetProfile(g)) continue;
            kept.Add(g);
        }

        return kept.ToArray();
    }

    private static Guid[] GetInstalledAudioServices(NativeMethods.BLUETOOTH_DEVICE_INFO info)
    {
        uint count = 0;
        // First call with null buffer to learn the count.
        NativeMethods.BluetoothEnumerateInstalledServices(IntPtr.Zero, ref info, ref count, null);
        if (count == 0)
        {
            return [];
        }

        var buffer = new Guid[count];
        var result = NativeMethods.BluetoothEnumerateInstalledServices(IntPtr.Zero, ref info, ref count, buffer);
        if (result != NativeMethods.ERROR_SUCCESS)
        {
            // Fall back to trying all four — safe, just slower.
            return BluetoothServiceGuids.AudioServices;
        }

        // Intersect with the audio set so we never poke unrelated profiles.
        var audioSet = new HashSet<Guid>(BluetoothServiceGuids.AudioServices);
        var matches = new List<Guid>(buffer.Length);
        for (var i = 0; i < count; i++)
        {
            if (audioSet.Contains(buffer[i]))
            {
                matches.Add(buffer[i]);
            }
        }

        return matches.ToArray();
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
