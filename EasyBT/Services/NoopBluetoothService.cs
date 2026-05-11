using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyBT.Models;

namespace EasyBT.Services;

public sealed class NoopBluetoothService : IBluetoothService
{
    public Task<IReadOnlyList<BluetoothDeviceInfo>> GetPairedDevicesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<BluetoothDeviceInfo>>([]);

    public Task ConnectAsync(ulong address, CancellationToken ct = default) => Task.CompletedTask;

    public Task DisconnectAsync(ulong address, CancellationToken ct = default) => Task.CompletedTask;
}
