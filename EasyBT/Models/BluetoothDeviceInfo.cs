namespace EasyBT.Models;

public sealed record BluetoothDeviceInfo(ulong Address, string Name, bool IsConnected, int? BatteryPercent = null);
