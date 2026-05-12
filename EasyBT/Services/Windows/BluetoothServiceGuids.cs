using System;

namespace EasyBT.Services.Windows;

internal static class BluetoothServiceGuids
{
    public static readonly Guid A2dpSink         = new("0000110B-0000-1000-8000-00805F9B34FB");
    public static readonly Guid AvrcpController  = new("0000110E-0000-1000-8000-00805F9B34FB");
    public static readonly Guid Handsfree        = new("0000111E-0000-1000-8000-00805F9B34FB");
    public static readonly Guid Headset          = new("00001108-0000-1000-8000-00805F9B34FB");

    // Audio service GUIDs toggled together to mirror Windows Settings → Bluetooth Connect/Disconnect.
    public static readonly Guid[] AudioServices =
    [
        A2dpSink,
        AvrcpController,
        Handsfree,
        Headset,
    ];

    // Profiles that map to the Windows "Headphones" form-factor endpoint.
    public static bool IsHeadphonesProfile(Guid g) => g == A2dpSink || g == AvrcpController;

    // Profiles that map to the Windows "Headset" form-factor endpoints (Render + Capture).
    public static bool IsHeadsetProfile(Guid g) => g == Handsfree || g == Headset;
}
