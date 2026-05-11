using System;

namespace EasyBT.Services.Windows;

internal static class BluetoothServiceGuids
{
    // Audio service GUIDs toggled together to mirror Windows Settings → Bluetooth Connect/Disconnect.
    public static readonly Guid[] AudioServices =
    [
        new Guid("0000110B-0000-1000-8000-00805F9B34FB"), // A2DP Sink
        new Guid("0000110E-0000-1000-8000-00805F9B34FB"), // AVRCP Controller
        new Guid("0000111E-0000-1000-8000-00805F9B34FB"), // Handsfree
        new Guid("00001108-0000-1000-8000-00805F9B34FB"), // Headset (HSP)
    ];
}
