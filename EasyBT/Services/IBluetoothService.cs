using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyBT.Models;

namespace EasyBT.Services;

public interface IBluetoothService
{
    Task<IReadOnlyList<BluetoothDeviceInfo>> GetPairedDevicesAsync(CancellationToken ct = default);
    Task ConnectAsync(ulong address, CancellationToken ct = default);
    Task DisconnectAsync(ulong address, CancellationToken ct = default);
}
