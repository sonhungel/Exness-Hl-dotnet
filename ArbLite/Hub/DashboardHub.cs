using ArbLite.Models;
using Microsoft.AspNetCore.SignalR;

namespace ArbLite.Hub;

// SignalR hub — clients kết nối tới /hub
public sealed class DashboardHub : Microsoft.AspNetCore.SignalR.Hub { }

// Broadcast service — inject IHubContext để push dữ liệu real-time
public sealed class DashboardBroadcaster
{
    private readonly IHubContext<DashboardHub> _ctx;

    public DashboardBroadcaster(IHubContext<DashboardHub> ctx) => _ctx = ctx;

    public Task BroadcastSnapshot(ArbSnapshot snap) =>
        _ctx.Clients.All.SendAsync("snapshot", snap);

    public Task BroadcastSignal(ArbSignal sig) =>
        _ctx.Clients.All.SendAsync("signal", sig);
}
