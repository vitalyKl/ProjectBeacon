namespace ProjectBeacon.Application.Devices;

using Application.Persistence;
using Domain.Entities.Devices;

internal interface ICommandCompletion
{
    Task ApplyAsync(IBeaconDb db, WorkstationCommand row, bool success, string? resultJson, string? error, CancellationToken ct);
}
