using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EasyBT.Services.Windows;

[Flags]
internal enum AudioProfileSuppression
{
    None                = 0,
    HeadphonesDisabled  = 1 << 0, // → skip A2DP + AVRCP on Connect
    HeadsetDisabled     = 1 << 1, // → skip HFP + HSP on Connect
}

/// <summary>
/// Read-only view of the Windows audio endpoint enable/disable state. Lets
/// <see cref="WindowsBluetoothService"/> avoid calling BluetoothSetServiceState(ENABLE) on
/// profiles whose endpoints the user has explicitly disabled in Sound Settings — that ENABLE
/// call is what was clobbering the persisted Disabled state on reconnect.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class AudioEndpointInspector
{
    /// <summary>
    /// Returns which profile groups (Headphones / Headset) the user has disabled in Windows for
    /// the given BT device.
    ///
    /// Sources of truth (in order):
    ///   1. The persistent <c>DeviceState</c> value in
    ///      <c>HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{Render|Capture}\{guid}</c>
    ///      — survives the BT-service teardown that decays the runtime state to NotPresent.
    ///   2. <see cref="NativeMethods.IMMDevice.GetState"/> as a backup for endpoints with no
    ///      registry entry yet.
    ///
    /// Match strategy: an endpoint is owned by this BT device when its
    /// <c>PKEY_Device_FriendlyName</c> contains the BT device name as a substring — Windows
    /// formats them as "Headphones (DeviceName Stereo)" / "Headset (DeviceName Hands-Free AG)".
    /// </summary>
    public static AudioProfileSuppression GetDisabledProfilesFor(ulong btAddress, string btName)
    {
        try
        {
            return GetDisabledProfilesCore(btName);
        }
        catch
        {
            return AudioProfileSuppression.None;
        }
    }

    private static AudioProfileSuppression GetDisabledProfilesCore(string btName)
    {
        var matched = AudioProfileSuppression.None;

        var nameNeedle = (btName ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(nameNeedle))
        {
            return matched;
        }

        var enumeratorType = Type.GetTypeFromCLSID(typeof(NativeMethods.MMDeviceEnumerator).GUID);
        if (enumeratorType is null) return matched;

        object? enumeratorObj = null;
        NativeMethods.IMMDeviceCollection? collection = null;
        try
        {
            enumeratorObj = Activator.CreateInstance(enumeratorType);
            if (enumeratorObj is not NativeMethods.IMMDeviceEnumerator enumerator) return matched;

            // eAll=2 covers both Render and Capture; STATEMASK_ALL includes Disabled, NotPresent, etc.
            if (enumerator.EnumAudioEndpoints(dataFlow: 2, NativeMethods.DEVICE_STATEMASK_ALL, out collection) < 0
                || collection is null)
            {
                return matched;
            }

            if (collection.GetCount(out var count) < 0) return matched;

            for (uint i = 0; i < count; i++)
            {
                ProcessEndpoint(collection, i, nameNeedle, ref matched);
            }
        }
        finally
        {
            if (collection is not null) Marshal.ReleaseComObject(collection);
            if (enumeratorObj is not null) Marshal.ReleaseComObject(enumeratorObj);
        }

        return matched;
    }

    private static void ProcessEndpoint(
        NativeMethods.IMMDeviceCollection collection,
        uint index,
        string nameNeedle,
        ref AudioProfileSuppression matched)
    {
        NativeMethods.IMMDevice? device = null;
        NativeMethods.IPropertyStore? store = null;
        try
        {
            if (collection.Item(index, out device) < 0 || device is null) return;

            // Read persistent state from registry first; fall back to runtime state.
            bool persistentDisabled = false;
            if (device.GetId(out var endpointId) >= 0 && !string.IsNullOrEmpty(endpointId))
            {
                var guid = ExtractEndpointGuid(endpointId);
                if (guid is not null)
                {
                    var regState = ReadRegistryDeviceState(guid);
                    if (regState.HasValue && IsPersistentlyDisabled(regState.Value))
                    {
                        persistentDisabled = true;
                    }
                }
            }
            if (!persistentDisabled)
            {
                if (device.GetState(out var state) < 0) return;
                if (state != NativeMethods.DEVICE_STATE_DISABLED) return;
            }

            if (device.OpenPropertyStore(NativeMethods.STGM_READ, out store) < 0 || store is null) return;

            // Match this endpoint to *our* BT device by friendly name; otherwise we don't care.
            var nameKey = NativeMethods.PKEY_Device_FriendlyName;
            if (store.GetValue(ref nameKey, out var namePv) < 0) return;
            string? friendly;
            try { friendly = ReadString(ref namePv); }
            finally { NativeMethods.PropVariantClear(ref namePv); }
            if (string.IsNullOrEmpty(friendly)) return;
            if (!friendly.ToLowerInvariant().Contains(nameNeedle, StringComparison.Ordinal)) return;

            var ffKey = NativeMethods.PKEY_AudioEndpoint_FormFactor;
            if (store.GetValue(ref ffKey, out var ffPv) < 0) return;
            uint formFactor;
            try { formFactor = ReadUInt32(ref ffPv); }
            finally { NativeMethods.PropVariantClear(ref ffPv); }

            if (formFactor == NativeMethods.FormFactor_Headphones)
                matched |= AudioProfileSuppression.HeadphonesDisabled;
            else if (formFactor == NativeMethods.FormFactor_Headset)
                matched |= AudioProfileSuppression.HeadsetDisabled;
        }
        finally
        {
            if (store is not null) Marshal.ReleaseComObject(store);
            if (device is not null) Marshal.ReleaseComObject(device);
        }
    }

    // Endpoint IDs are formatted "{0.0.0.00000000}.{xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}".
    // The trailing "{guid}" is the registry subkey name under MMDevices\Audio\{Render|Capture}.
    private static string? ExtractEndpointGuid(string endpointId)
    {
        var lastBrace = endpointId.LastIndexOf('{');
        if (lastBrace < 0) return null;
        return endpointId.Substring(lastBrace);
    }

    private static uint? ReadRegistryDeviceState(string guidWithBraces)
    {
        foreach (var sub in new[] { "Render", "Capture" })
        {
            var path = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{sub}\{guidWithBraces}";
            if (NativeMethods.RegOpenKeyEx(NativeMethods.HKEY_LOCAL_MACHINE, path, 0, NativeMethods.KEY_READ, out var hKey) != 0)
                continue;
            try
            {
                uint size = 4;
                var buffer = Marshal.AllocHGlobal(4);
                try
                {
                    if (NativeMethods.RegQueryValueEx(hKey, "DeviceState", IntPtr.Zero, out var type, buffer, ref size) == 0
                        && type == NativeMethods.REG_DWORD && size == 4)
                    {
                        return unchecked((uint)Marshal.ReadInt32(buffer));
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { NativeMethods.RegCloseKey(hKey); }
        }
        return null;
    }

    /// <summary>
    /// Detect "user has explicitly disabled this endpoint via Sound Settings" from the registry
    /// DeviceState DWORD. Two encodings observed across Windows versions:
    ///   - 0x10000001 / any value with the high 0x10000000 bit set (most common on modern Windows;
    ///     IPolicyConfig::SetEndpointVisibility writes this when the user toggles "Disable")
    ///   - 0x00000002 (the documented DEVICE_STATE_DISABLED bit, seen on older builds)
    /// We accept either as evidence of user intent.
    /// </summary>
    private static bool IsPersistentlyDisabled(uint deviceState)
        => (deviceState & 0x10000000u) != 0 || (deviceState & NativeMethods.DEVICE_STATE_DISABLED) != 0;

    private static string? ReadString(ref NativeMethods.PROPVARIANT pv)
        => pv.vt == NativeMethods.VT_LPWSTR ? Marshal.PtrToStringUni(pv.data1) : null;

    private static uint ReadUInt32(ref NativeMethods.PROPVARIANT pv)
        => pv.vt == NativeMethods.VT_UI4 ? unchecked((uint)pv.data1.ToInt64()) : 0u;
}
